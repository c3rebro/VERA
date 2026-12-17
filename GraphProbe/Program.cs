// GraphProbe - checks whether the Microsoft Graph route to your mailbox works.
//
// CONTENT-FREE BY DESIGN: prints only status codes, counts, lengths and granted scopes.
// It never prints subjects, senders, names, addresses or bodies, so its output is safe to paste anywhere.
// It is READ-ONLY: it never sends, moves or changes anything.
//
// Usage:  dotnet run -- --client-id <app-registration-guid> [--tenant organizations] [--scopes Mail.Read,Tasks.ReadWrite]
// Run it twice: the first run opens a browser sign-in, the second should be silent (token cache works).

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Azure.Identity;

string Arg(string name, string? fallback = null)
{
    var i = Array.IndexOf(args, "--" + name);
    if (i >= 0 && i + 1 < args.Length) return args[i + 1];
    return fallback ?? throw new ArgumentException($"missing --{name}");
}

string clientId, tenant;
string[] scopeNames;
try
{
    clientId = Arg("client-id");
    tenant = Arg("tenant", "organizations");
    scopeNames = Arg("scopes", "Mail.Read").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
catch (ArgumentException e)
{
    Console.WriteLine($"{e.Message}\nUsage: dotnet run -- --client-id <guid> [--tenant organizations] [--scopes Mail.Read,...]");
    return 2;
}

var scopes = scopeNames.Select(s => $"https://graph.microsoft.com/{s}").ToArray();
var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VERA");
Directory.CreateDirectory(dir);
var recordPath = Path.Combine(dir, "graph-auth-record.json");

void Line(string check, string result) => Console.WriteLine($"{check,-44} {result}");

// ------------------------------------------------------------------ 1. sign-in
var options = new InteractiveBrowserCredentialOptions
{
    ClientId = clientId,
    TenantId = tenant,
    RedirectUri = new Uri("http://localhost"),
    TokenCachePersistenceOptions = new TokenCachePersistenceOptions { Name = "VERA" },
};

var hadRecord = File.Exists(recordPath);
if (hadRecord)
{
    await using var fs = File.OpenRead(recordPath);
    options.AuthenticationRecord = await AuthenticationRecord.DeserializeAsync(fs);
}

var credential = new InteractiveBrowserCredential(options);
var ctx = new TokenRequestContext(scopes);
AccessToken token;
var sw = Stopwatch.StartNew();
try
{
    if (!hadRecord)
    {
        Console.WriteLine("First run: a browser window opens for sign-in. Use your work account.");
        var record = await credential.AuthenticateAsync(ctx);
        await using var fs = File.Create(recordPath);
        await record.SerializeAsync(fs);
        sw.Restart();
    }
    token = await credential.GetTokenAsync(ctx);
}
catch (Exception e)
{
    var code = Regex.Match(e.Message, @"AADSTS\d+[^\r\n]{0,200}").Value;
    Line("sign-in", "FAILED " + (code.Length > 0 ? code : e.GetType().Name));
    Console.WriteLine("\nTypical causes: AADSTS65001/90094 = admin consent needed; AADSTS700016 = wrong client id;");
    Console.WriteLine("AADSTS50011 = redirect URI http://localhost not registered; AADSTS53003 = blocked by conditional access.");
    return 1;
}

Line("sign-in", hadRecord ? $"OK (silent, {sw.ElapsedMilliseconds} ms - token cache works)" : "OK (interactive)");

// ------------------------------------------------------------------ 2. what was actually granted
string granted = "";
try
{
    var payload = token.Token.Split('.')[1].Replace('-', '+').Replace('_', '/');
    payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
    using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
    granted = doc.RootElement.TryGetProperty("scp", out var scp) ? scp.GetString() ?? "" : "";
}
catch { /* token not a readable JWT - ignore */ }
Line("scopes in token", string.IsNullOrEmpty(granted) ? "(could not read)" : granted);
Line("token valid for", $"{(token.ExpiresOn - DateTimeOffset.UtcNow).TotalMinutes:F0} min");
Line("Mail.Send granted (not tested/used)", granted.Contains("Mail.Send") ? "yes" : "no");

// ------------------------------------------------------------------ 3. read-only Graph calls
using var http = new HttpClient { BaseAddress = new Uri("https://graph.microsoft.com/v1.0/") };
http.DefaultRequestHeaders.Authorization = new("Bearer", token.Token);

async Task<(string status, JsonElement? json)> Get(string url, string? prefer = null)
{
    using var req = new HttpRequestMessage(HttpMethod.Get, url);
    if (prefer is not null) req.Headers.Add("Prefer", prefer);
    using var res = await http.SendAsync(req);
    var text = await res.Content.ReadAsStringAsync();
    if (res.IsSuccessStatusCode) return ("OK", JsonDocument.Parse(text).RootElement.Clone());
    var errCode = "";
    try { errCode = JsonDocument.Parse(text).RootElement.GetProperty("error").GetProperty("code").GetString(); } catch { }
    return ($"HTTP {(int)res.StatusCode} {errCode}", null);
}

var (st, inbox) = await Get("me/mailFolders/inbox?$select=totalItemCount,unreadItemCount");
Line("read Inbox folder", st == "OK"
    ? $"OK  total={inbox!.Value.GetProperty("totalItemCount")} unread={inbox.Value.GetProperty("unreadItemCount")}"
    : st);

(st, var sent) = await Get("me/mailFolders/sentitems?$select=totalItemCount");
Line("read Sent Items folder", st == "OK" ? $"OK  total={sent!.Value.GetProperty("totalItemCount")}" : st);

(st, var msg) = await Get("me/mailFolders/inbox/messages?$top=1&$select=id,conversationId,body",
    prefer: "outlook.body-content-type=\"text\"");
if (st == "OK" && msg!.Value.GetProperty("value").GetArrayLength() > 0)
{
    var m = msg.Value.GetProperty("value")[0];
    var body = m.GetProperty("body");
    var content = body.GetProperty("content").GetString() ?? "";
    Line("read message as plain text", $"OK  contentType={body.GetProperty("contentType").GetString()} length={content.Length} " +
        $"htmlTags={(content.Contains("<html", StringComparison.OrdinalIgnoreCase) ? "yes" : "no")} " +
        $"conversationId={(m.TryGetProperty("conversationId", out _) ? "yes" : "no")}");
}
else Line("read message as plain text", st == "OK" ? "OK but inbox empty" : st);

(st, var delta) = await Get("me/mailFolders/inbox/messages/delta?$select=id", prefer: "odata.maxpagesize=1");
Line("incremental sync (delta query)", st == "OK"
    ? $"OK  paging={(delta!.Value.TryGetProperty("@odata.nextLink", out _) ? "nextLink" : "deltaLink")}" : st);

if (scopeNames.Any(s => s.StartsWith("Tasks")))
{
    (st, var plan) = await Get("me/planner/tasks?$top=1&$select=id");
    Line("read Planner tasks", st == "OK" ? $"OK  returned={plan!.Value.GetProperty("value").GetArrayLength()}" : st);
}

Console.WriteLine("\nDone. Nothing was sent, moved or modified.");
return 0;
