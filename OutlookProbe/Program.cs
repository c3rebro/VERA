// OutlookProbe - checks whether classic Outlook can be read through COM automation.
//
// CONTENT-FREE BY DESIGN: prints only counts, timings, lengths and yes/no flags.
// It never prints subjects, senders, names, addresses or bodies, so its output is safe to paste anywhere.
// READ-ONLY: it never sends, saves, moves or changes anything. (It creates one unsaved in-memory MailItem
// to prove that drafting is possible, then discards it.)
//
// Usage: dotnet run                 connection and reading checks
//        dotnet run -- --folders    folder tree of every mail store: folder names + item counts only,
//                                   and which folders the assistant's reader covers (names are masked if they contain addresses)
// Needs classic Outlook (not "new Outlook") to be installed; it attaches to the running instance.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

void Line(string check, string result) => Console.WriteLine($"{check,-44} {result}");

var exitCode = 0;
// COM objects must be used from an STA thread.
var foldersMode = args.Contains("--folders");
var worker = new Thread(() => exitCode = foldersMode ? Folders() : Run());
worker.SetApartmentState(ApartmentState.STA);
worker.Start();
if (!worker.Join(TimeSpan.FromSeconds(90)))
{
    Console.WriteLine("\nTIMEOUT after 90 s. A security prompt may be waiting for a click in Outlook");
    Console.WriteLine("(\"A program is trying to access e-mail addresses...\"). That is itself an important result.");
    Environment.Exit(3);
}
return exitCode;

int Run()
{
    try
    {
        var type = Type.GetTypeFromProgID("Outlook.Application")
                   ?? throw new InvalidOperationException("Outlook.Application is not registered (classic Outlook missing?)");
        dynamic app = Activator.CreateInstance(type)!;   // attaches to the running Outlook if there is one
        Line("connect to Outlook via COM", $"OK  version={app.Version}");

        dynamic session = app.Session;
        dynamic stores = session.Stores;
        int storeCount = stores.Count, cached = 0;
        for (var i = 1; i <= storeCount; i++)
        {
            try { if ((bool)stores.Item(i).IsCachedExchange) cached++; } catch (COMException) { }
        }
        Line("mail stores", $"{storeCount} total, {cached} cached-Exchange (local copy = fast reads)");

        dynamic inbox = session.GetDefaultFolder(6);   // olFolderInbox
        dynamic sent = session.GetDefaultFolder(5);    // olFolderSentMail
        Line("Inbox items (default store)", ((int)inbox.Items.Count).ToString());
        Line("Sent Items (default store)", ((int)sent.Items.Count).ToString());

        // Date filter = what an incremental "new since last run" fetch needs. The date format is locale dependent.
        var since = DateTime.Now.AddDays(-7).Date.ToString("g", CultureInfo.CurrentCulture);
        try
        {
            dynamic recent = inbox.Items.Restrict($"[ReceivedTime] >= '{since}'");
            Line("Inbox items last 7 days (Restrict filter)", ((int)recent.Count).ToString());
        }
        catch (COMException e) { Line("Inbox items last 7 days (Restrict filter)", $"FAILED 0x{e.HResult:X8}"); }

        // Read the 25 newest inbox items and check everything the pipeline needs, without printing content.
        dynamic items = inbox.Items;
        items.Sort("[ReceivedTime]", true);
        int read = 0, mails = 0, bodyOk = 0, htmlOnly = 0, convOk = 0, smtpTried = 0, smtpOk = 0, errors = 0;
        long bodyChars = 0;
        var sw = Stopwatch.StartNew();
        dynamic item = items.GetFirst();
        while (item != null && read < 25)
        {
            read++;
            try
            {
                if ((int)item.Class == 43)   // olMail (skips meeting requests, reports, ...)
                {
                    mails++;
                    string body = item.Body ?? "";
                    bodyChars += body.Length;
                    if (body.Length > 0) bodyOk++;
                    else if (((string)(item.HTMLBody ?? "")).Length > 0) htmlOnly++;
                    if (!string.IsNullOrEmpty((string)item.ConversationID)) convOk++;
                    smtpTried++;
                    if (ResolveSmtp(item).Contains('@')) smtpOk++;
                }
            }
            catch (COMException) { errors++; }
            item = items.GetNext();
        }
        sw.Stop();

        Line("items read (newest)", $"{read}  (of which mails: {mails}, COM errors: {errors})");
        Line("time per item", mails > 0 ? $"{sw.ElapsedMilliseconds / (double)Math.Max(read, 1):F0} ms" : "n/a");
        Line("plain-text body available", $"{bodyOk}/{mails}  (HTML-only: {htmlOnly}, avg length {(bodyOk > 0 ? bodyChars / bodyOk : 0)} chars)");
        Line("conversation id available", $"{convOk}/{mails}");
        Line("sender e-mail address resolvable (SMTP)", $"{smtpOk}/{smtpTried}");

        dynamic draft = app.CreateItem(0);   // olMailItem, not saved
        Line("create unsaved MailItem (for drafts)", draft != null ? "OK" : "FAILED");

        Console.WriteLine("\nDone. Nothing was sent, saved, moved or modified.");
        Console.WriteLine("Did a security dialog appear in Outlook while this ran? If yes, tell me which text it showed.");
        return 0;
    }
    catch (COMException e)
    {
        Line("COM call", $"FAILED 0x{e.HResult:X8} {e.Message.Split('\n')[0]}");
        Console.WriteLine("0x80080005 / 0x800706BA usually means Outlook runs elevated or in another user session than this program.");
        Console.WriteLine("0x80004005 often means a blocked prompt or a profile that is not fully loaded.");
        return 1;
    }
    catch (Exception e)
    {
        Line("probe", $"FAILED {e.GetType().Name}: {e.Message.Split('\n')[0]}");
        return 1;
    }
}

// Folder tree of every store. Coverage mirrors OutlookComMailSource: Inbox + all its subfolders, Sent Items (without subfolders),
// both only in the default mailbox. Item counts are for mail folders only.
int Folders()
{
    try
    {
        var type = Type.GetTypeFromProgID("Outlook.Application")
                   ?? throw new InvalidOperationException("Outlook.Application is not registered (classic Outlook missing?)");
        dynamic app = Activator.CreateInstance(type)!;
        dynamic session = app.Session;
        dynamic inbox = session.GetDefaultFolder(6);
        dynamic sent = session.GetDefaultFolder(5);
        string defaultStore = inbox.StoreID, inboxId = inbox.EntryID, sentId = sent.EntryID;
        var since = DateTime.Now.AddDays(-14).Date.ToString("g", CultureInfo.CurrentCulture);

        static string Mask(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", @"[\w.\-+]+@", "...@");

        void Walk(dynamic folder, int depth, int coverage, bool isDefaultStore)
        {
            // coverage: 0 = not read, 1 = read (Inbox tree), 2 = only this folder is read (Sent Items)
            string name = folder.Name;
            string id = folder.EntryID;
            if (isDefaultStore && depth == 1)
                coverage = id == inboxId ? 1 : id == sentId ? 2 : 0;

            int itemType = -1;
            try { itemType = (int)folder.DefaultItemType; } catch (COMException) { }
            if (itemType == 0)   // olMailItem folders only
            {
                int total = -1, recent = -1;
                try
                {
                    total = (int)folder.Items.Count;
                    var field = id == sentId ? "[SentOn]" : "[ReceivedTime]";
                    recent = (int)folder.Items.Restrict($"{field} >= '{since}'").Count;
                }
                catch (COMException) { }
                var mark = coverage == 0 ? "   " : "READ";
                Console.WriteLine($"  {mark}  {new string(' ', depth * 2)}{Mask(name),-34} items={total,6}   last 14 days={recent,4}");
            }
            if (depth >= 4) return;
            dynamic subs = folder.Folders;
            int n = subs.Count;
            for (var i = 1; i <= n; i++)
                Walk(subs.Item(i), depth + 1, coverage == 1 ? 1 : 0, isDefaultStore);
        }

        dynamic stores = session.Stores;
        for (var s = 1; s <= (int)stores.Count; s++)
        {
            dynamic store = stores.Item(s);
            bool isDefault = (string)store.StoreID == defaultStore;
            string kind;
            try { kind = (bool)store.IsDataFileStore ? "local data file (PST/OST)" : $"Exchange, cached={(bool)store.IsCachedExchange}"; }
            catch (COMException) { kind = "unknown"; }
            Console.WriteLine($"\nSTORE {s}: {Mask((string)store.DisplayName)} | {kind}" +
                              (isDefault ? " | DEFAULT MAILBOX - this is the one the assistant reads" : " | not read by the assistant"));
            dynamic root = store.GetRootFolder();
            dynamic top = root.Folders;
            for (var i = 1; i <= (int)top.Count; i++) Walk(top.Item(i), 1, 0, isDefault);
        }
        Console.WriteLine("\nREAD = covered by the assistant's reader today. Counts: all items / items of the last 14 days (by received date).");
        return 0;
    }
    catch (Exception e)
    {
        Console.WriteLine($"folder listing FAILED: {e.GetType().Name} {e.Message.Split('\n')[0]}");
        return 1;
    }
}

// Exchange senders come back as X500 addresses; the real SMTP address has to be resolved.
static string ResolveSmtp(dynamic mail)
{
    try
    {
        if (((string)(mail.SenderEmailType ?? "")) == "SMTP") return mail.SenderEmailAddress ?? "";
        dynamic sender = mail.Sender;
        if (sender == null) return "";
        dynamic user = sender.GetExchangeUser();
        return user == null ? "" : (string)user.PrimarySmtpAddress;
    }
    catch (COMException) { return ""; }
}
