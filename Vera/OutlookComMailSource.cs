using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Reads mails from the running classic Outlook through COM automation (late-bound, no interop assemblies needed).
/// Read-only. Works only while classic Outlook is installed - when it is retired, swap this class for another
/// IMailSource (Graph, .eml export); nothing else in the app knows about COM.
/// All COM calls run on a dedicated STA thread.
/// </summary>
public class OutlookComMailSource(
    int daysBack, bool includeSent, bool includeSubfolders, IReadOnlyList<string> extraFolders, IReadOnlyList<string> extraMailboxes,
    ILogger<OutlookComMailSource> log) : IMailSource
{
    private string _ownSmtp = "";   // the owner's own address: tells sent mails from received ones in folders that hold both
    private const int OlFolderSentMail = 5;
    private const int OlFolderInbox = 6;
    private const int OlMail = 43;

    public Task<List<SourceMail>> GetMailsAsync(int? window = null)
    {
        var tcs = new TaskCompletionSource<List<SourceMail>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(Read(window ?? daysBack)); }
            catch (Exception e) { tcs.SetException(e); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    // ------------------------------------------------------------------ counting (statistics)

    // Folders that hold no mail of the owner's in the sense of a count: deleted, junk, drafts, outbox and Outlook's own bookkeeping.
    private static readonly HashSet<string> NotCounted = new(StringComparer.OrdinalIgnoreCase)
    {
        "Deleted Items", "Gelöschte Elemente", "Junk Email", "Junk-E-Mail", "Drafts", "Entwürfe", "Outbox", "Postausgang",
        "Sync Issues", "Synchronisierungsprobleme", "Conversation History", "Unterhaltungsverlauf", "Conversation Action Settings",
        "Yammer Root", "Files", "Dateien", "RSS Feeds", "RSS-Feeds", "Search Folders", "Suchordner"
    };

    public Task<MailCounts> CountAsync(DateOnly from, DateOnly to)
    {
        var tcs = new TaskCompletionSource<MailCounts>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(Count(from, to)); }
            catch (Exception e) { tcs.SetException(e); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    /// <summary>
    /// Counts the mails of every mail folder of the default mailbox, of its Online Archive and of the extra mailboxes - not just the folders the
    /// analysis reads - by the day they were sent (local time). Inbox + Sent Items of the extra mailboxes count as Inbox and Sent.
    /// The Table object returns the rows in one go (about 500 mails a second); only the date and the message class are asked for.
    /// </summary>
    private MailCounts Count(DateOnly from, DateOnly to)
    {
        var type = Type.GetTypeFromProgID("Outlook.Application")
                   ?? throw new InvalidOperationException("Outlook.Application is not registered - classic Outlook is not installed.");
        dynamic app = Activator.CreateInstance(type)!;
        dynamic session = app.Session;
        var counts = new Dictionary<(DateOnly, string), int>();
        var problems = new List<string>();
        var first = from.ToDateTime(TimeOnly.MinValue);
        var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue);

        string defaultName = (string)session.DefaultStore.DisplayName;
        string inboxId = (string)session.GetDefaultFolder(OlFolderInbox).EntryID;
        string sentId = (string)session.GetDefaultFolder(OlFolderSentMail).EntryID;

        // 1. the default mailbox: Inbox tree, Sent Items, the folders the reader takes in as well (the Archive), everything else as "other"
        dynamic root = session.DefaultStore.GetRootFolder();
        foreach (var top in Children(root))
        {
            string name = (string)top.Name;
            if (NotCounted.Contains(name)) continue;
            string id = (string)top.EntryID;
            var group = id == inboxId ? MailGroups.Inbox
                : id == sentId ? MailGroups.Sent
                : extraFolders.Any(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)) ? MailGroups.Archive
                : MailGroups.Other;
            CountFolder(top, group, first, end, counts, problems);
        }

        // 2. the Online Archive of the default mailbox ("Online Archive - <address>"): old mail lives here, and it must not make the older weeks look empty
        int stores = session.Stores.Count;
        for (var i = 1; i <= stores; i++)
        {
            dynamic store = session.Stores.Item(i);
            string display = (string)store.DisplayName;
            if (display.Length <= defaultName.Length || !display.EndsWith(defaultName, StringComparison.OrdinalIgnoreCase)) continue;
            try { foreach (var top in Children(store.GetRootFolder())) if (!NotCounted.Contains((string)top.Name)) CountFolder(top, MailGroups.OnlineArchive, first, end, counts, problems); }
            catch (COMException e) { problems.Add($"Online Archive: 0x{e.HResult:X8}"); }
        }

        // 3. the extra mailboxes the reader takes in (a shared mailbox): their Inbox and Sent Items are Inbox and Sent
        foreach (var mailbox in extraMailboxes)
        {
            dynamic store = FindStore(session, mailbox);
            if (store == null) { problems.Add($"Mailbox '{mailbox}' not found"); continue; }
            try
            {
                string storeInbox = (string)store.GetDefaultFolder(OlFolderInbox).EntryID, storeSent = (string)store.GetDefaultFolder(OlFolderSentMail).EntryID;
                foreach (var top in Children(store.GetRootFolder()))
                {
                    if (NotCounted.Contains((string)top.Name)) continue;
                    string id = (string)top.EntryID;
                    CountFolder(top, id == storeInbox ? MailGroups.Inbox : id == storeSent ? MailGroups.Sent : MailGroups.Other, first, end, counts, problems);
                }
            }
            catch (COMException e) { problems.Add($"Mailbox '{mailbox}': 0x{e.HResult:X8}"); }
        }

        var groups = MailGroups.All(inboxRead: true, sentRead: includeSent, archiveRead: extraFolders.Count > 0);
        var days = counts.Select(kv => new MailCountDay(kv.Key.Item1, kv.Key.Item2, kv.Value)).OrderBy(d => d.Day).ThenBy(d => d.Group).ToList();
        log.LogInformation("Outlook: counted {Mails} mails from {From} to {To}{Problems}", days.Sum(d => d.Count), from, to, problems.Count > 0 ? $" ({problems.Count} folder(s) could not be counted)" : "");
        return new MailCounts(groups, days, problems);
    }

    private static List<dynamic> Children(dynamic folder)
    {
        var list = new List<dynamic>();
        dynamic subs = folder.Folders;
        int n = subs.Count;
        for (var i = 1; i <= n; i++) list.Add(subs.Item(i));
        return list;
    }

    private static void CountFolder(dynamic folder, string group, DateTime first, DateTime end, Dictionary<(DateOnly, string), int> into, List<string> problems)
    {
        try
        {
            // mail folders only (not the calendar, contacts, tasks), and not an empty one
            if ((int)folder.DefaultItemType == 0 && (int)folder.Items.Count > 0)
            {
                var filter = $"[SentOn] >= '{first.ToString("g", CultureInfo.CurrentCulture)}' And [SentOn] < '{end.ToString("g", CultureInfo.CurrentCulture)}'";
                dynamic table = folder.GetTable(filter);
                table.Columns.RemoveAll();
                table.Columns.Add("SentOn");
                table.Columns.Add("MessageClass");
                while (!(bool)table.EndOfTable)
                {
                    dynamic row = table.GetNextRow();
                    var messageClass = (string)(row.Item("MessageClass") ?? "");
                    // mails only: not meeting requests, reports or Outlook's hidden rule templates ("IPM.Note.Rules.OofTemplate...")
                    if (!messageClass.StartsWith("IPM.Note", StringComparison.Ordinal) || messageClass.StartsWith("IPM.Note.Rules", StringComparison.Ordinal)) continue;
                    DateTime sent = row.Item("SentOn");   // local time (checked against mails of known time), no conversion
                    var key = (DateOnly.FromDateTime(sent), group);
                    into[key] = into.GetValueOrDefault(key) + 1;
                }
            }
        }
        catch (COMException e) { problems.Add($"{(string)folder.Name}: 0x{e.HResult:X8}"); }

        foreach (var sub in Children(folder))
        {
            if (NotCounted.Contains((string)sub.Name)) continue;
            CountFolder(sub, group, first, end, into, problems);
        }
    }

    private List<SourceMail> Read(int days)
    {
        var type = Type.GetTypeFromProgID("Outlook.Application")
                   ?? throw new InvalidOperationException("Outlook.Application is not registered - classic Outlook is not installed.");
        dynamic app = Activator.CreateInstance(type)!;   // attaches to the running Outlook
        dynamic session = app.Session;
        var since = DateTime.Now.AddDays(-days).Date;

        _ownSmtp = OwnSmtp(session);
        var result = new List<SourceMail>();
        dynamic inbox = session.GetDefaultFolder(OlFolderInbox);
        CollectTree(inbox, "received", since, includeSubfolders, result);
        if (includeSent) CollectTree(session.GetDefaultFolder(OlFolderSentMail), "sent", since, false, result);

        // Extra top-level folders of the same mailbox, e.g. "Archive". They hold received and sent mails mixed ("auto").
        foreach (var name in extraFolders)
        {
            dynamic extra = FindTopLevel(inbox.Parent, name);
            if (extra == null) { log.LogWarning("Outlook folder '{Name}' not found in the default mailbox - skipped", name); continue; }
            CollectTree(extra, "auto", since, includeSubfolders, result);
        }

        // Additional mailboxes (for example a shared integration mailbox): their Inbox and Sent Items.
        foreach (var name in extraMailboxes)
        {
            dynamic store = FindStore(session, name);
            if (store == null) { log.LogWarning("Outlook mailbox '{Name}' not found - skipped", name); continue; }
            try
            {
                CollectTree(store.GetDefaultFolder(OlFolderInbox), "received", since, includeSubfolders, result);
                if (includeSent) CollectTree(store.GetDefaultFolder(OlFolderSentMail), "sent", since, false, result);
            }
            catch (COMException e) { log.LogWarning("mailbox '{Name}' could not be read: 0x{Hr:X8}", name, e.HResult); }
        }

        log.LogInformation("Outlook: read {Count} mails from the last {Days} days", result.Count, days);
        return result.OrderBy(m => m.ReceivedAt).ToList();
    }

    private void CollectTree(dynamic folder, string direction, DateTime since, bool recurse, List<SourceMail> into)
    {
        Collect(folder, direction, since, into);
        if (!recurse) return;
        dynamic subs = folder.Folders;
        int n = subs.Count;
        for (var i = 1; i <= n; i++) CollectTree(subs.Item(i), direction, since, true, into);
    }

    private void Collect(dynamic folder, string direction, DateTime since, List<SourceMail> into)
    {
        // The Restrict date format is locale dependent; the current culture's short date+time works.
        var date = since.ToString("g", CultureInfo.CurrentCulture);
        var filter = direction switch
        {
            "sent" => $"[SentOn] >= '{date}'",
            "received" => $"[ReceivedTime] >= '{date}'",
            _ => $"[ReceivedTime] >= '{date}' Or [SentOn] >= '{date}'"   // folders with both kinds, e.g. the Archive
        };
        dynamic items = folder.Items.Restrict(filter);

        dynamic item = items.GetFirst();
        while (item != null)
        {
            try
            {
                if ((int)item.Class == OlMail) into.Add(Map(item, direction, _ownSmtp));
            }
            catch (COMException e)
            {
                log.LogWarning("skipped one item: 0x{Hr:X8}", e.HResult);
            }
            item = items.GetNext();
        }
    }

    internal static dynamic? FindTopLevel(dynamic root, string name)
    {
        dynamic folders = root.Folders;
        int n = folders.Count;
        for (var i = 1; i <= n; i++)
        {
            dynamic f = folders.Item(i);
            if (string.Equals((string)f.Name, name, StringComparison.OrdinalIgnoreCase)) return f;
        }
        return null;
    }

    internal static dynamic? FindStore(dynamic session, string name)
    {
        dynamic stores = session.Stores;
        int n = stores.Count;
        for (var i = 1; i <= n; i++)
        {
            dynamic s = stores.Item(i);
            if (((string)s.DisplayName).Contains(name, StringComparison.OrdinalIgnoreCase)) return s;
        }
        return null;
    }

    private static string OwnSmtp(dynamic session)
    {
        try
        {
            dynamic user = session.CurrentUser.AddressEntry.GetExchangeUser();
            return user == null ? "" : (string)user.PrimarySmtpAddress;
        }
        catch (COMException) { return ""; }
    }

    private static SourceMail Map(dynamic item, string direction, string ownSmtp)
    {
        // Internet message id survives moves between folders; EntryID does not. Hash it into a short, stable id
        // so reports can cite mails as [o3fa91c2b] instead of a 100-character id.
        var stableKey = "";
        try { stableKey = (string)item.PropertyAccessor.GetProperty("http://schemas.microsoft.com/mapi/proptag/0x1035001F"); }
        catch (COMException) { }
        var internetId = stableKey;   // empty when Outlook has none
        if (string.IsNullOrEmpty(stableKey)) stableKey = (string)item.EntryID;
        var id = "o" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stableKey)))[..8].ToLowerInvariant();

        var smtp = ResolveSmtp(item);
        // A folder with both kinds of mail (the Archive) has no fixed direction: mail from the owner's own address is a sent mail.
        if (direction == "auto")
            direction = ownSmtp.Length > 0 && string.Equals(smtp, ownSmtp, StringComparison.OrdinalIgnoreCase) ? "sent" : "received";
        DateTime when = direction == "sent" ? item.SentOn : item.ReceivedTime;
        string senderName = item.SenderName ?? "";

        return new SourceMail(
            Id: id,
            ConversationId: (string)(item.ConversationID ?? ""),
            ReceivedAt: when.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture),
            From: smtp.Length > 0 ? $"{senderName} <{smtp}>" : senderName,
            Subject: (string)(item.Subject ?? ""),
            Body: (string)(item.Body ?? ""),
            To: (string)(item.To ?? ""),
            Cc: (string)(item.CC ?? ""),   // who only got a copy: a mail in which the owner is just in CC is mostly other people's business
            Direction: direction,
            MessageId: internetId ?? "",
            EntryId: (string)(item.EntryID ?? ""),
            StoreId: StoreOf(item));
    }

    private static string StoreOf(dynamic item)
    {
        try { return (string)item.Parent.StoreID; }
        catch (COMException) { return ""; }
    }

    // Exchange senders come back as X500 addresses; the real SMTP address has to be resolved.
    private static string ResolveSmtp(dynamic mail)
    {
        try
        {
            if (((string)(mail.SenderEmailType ?? "")) == "SMTP") return (string)(mail.SenderEmailAddress ?? "");
            dynamic sender = mail.Sender;
            if (sender == null) return "";
            dynamic user = sender.GetExchangeUser();
            return user == null ? "" : (string)user.PrimarySmtpAddress;
        }
        catch (COMException) { return ""; }
    }
}
