using System.Runtime.InteropServices;

public record MailRef(string Id, string? MessageId, string? EntryId, string? StoreId);
public record MailboxState(string Id, bool Found, bool Unread, string Folder, bool InInbox);
public record MailboxActionResult(string Id, bool Ok, string Detail, string? NewEntryId = null, string? NewStoreId = null,
                                  string? FromFolderId = null, string? FromStoreId = null);
public record UndoRef(MailRef Mail, string Detail, string? FromFolderId, string? FromStoreId);

/// <summary>
/// Things the owner can do to the real mailbox from the page: open a mail, mark it read, move it to the Archive - and undo that.
/// Deliberately small: nothing is ever deleted, a mail outside the Inbox is never moved, and the assistant only touches mails it knows
/// (the ids come from its own database, never from the request). All COM calls run on a dedicated STA thread.
/// </summary>
public class OutlookActions(
    IReadOnlyList<string> extraFolders, IReadOnlyList<string> extraMailboxes, string archiveFolder, ILogger<OutlookActions> log)
{
    private const int OlInbox = 6, OlSent = 5, OlMail = 43;
    private const string MessageIdProperty = "http://schemas.microsoft.com/mapi/proptag/0x1035001F";

    private static Task<T> OnSta<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(work()); }
            catch (Exception e) { tcs.SetException(e); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static dynamic Session()
    {
        var type = Type.GetTypeFromProgID("Outlook.Application")
                   ?? throw new InvalidOperationException("Classic Outlook is not installed.");
        dynamic app = Activator.CreateInstance(type)!;
        return app.Session;
    }

    // ------------------------------------------------------------------ finding a mail

    private static IEnumerable<dynamic> Walk(dynamic folder)
    {
        yield return folder;
        dynamic subs = folder.Folders;
        int n = subs.Count;
        for (var i = 1; i <= n; i++)
            foreach (var f in Walk(subs.Item(i))) yield return f;
    }

    /// <summary>Where a moved mail can be: the Inbox tree, Sent Items, the configured extra folders (Archive) and extra mailboxes.</summary>
    private IEnumerable<dynamic> SearchFolders(dynamic session)
    {
        dynamic inbox = session.GetDefaultFolder(OlInbox);
        foreach (var f in Walk(inbox)) yield return f;
        yield return session.GetDefaultFolder(OlSent);
        foreach (var name in extraFolders)
        {
            dynamic extra = OutlookComMailSource.FindTopLevel(inbox.Parent, name);
            if (extra != null) foreach (var f in Walk(extra)) yield return f;
        }
        foreach (var name in extraMailboxes)
        {
            dynamic store = OutlookComMailSource.FindStore(session, name);
            if (store == null) continue;
            dynamic shared = null;
            try { shared = store.GetDefaultFolder(OlInbox); } catch (COMException) { }
            if (shared != null) foreach (var f in Walk(shared)) yield return f;
        }
    }

    private static bool SameMessage(dynamic item, string? messageId)
    {
        if (string.IsNullOrEmpty(messageId)) return true;
        try { return string.Equals((string)item.PropertyAccessor.GetProperty(MessageIdProperty), messageId, StringComparison.Ordinal); }
        catch (COMException) { return true; }
    }

    /// <summary>Fast path by entry id; if the mail was moved meanwhile (new entry id) search the folders by internet message id.</summary>
    private dynamic? Find(dynamic session, MailRef r)
    {
        if (!string.IsNullOrEmpty(r.EntryId))
        {
            try
            {
                dynamic item = string.IsNullOrEmpty(r.StoreId) ? session.GetItemFromID(r.EntryId) : session.GetItemFromID(r.EntryId, r.StoreId);
                if (item != null && (int)item.Class == OlMail && SameMessage(item, r.MessageId)) return item;
            }
            catch (COMException) { /* moved or deleted: look it up by message id below */ }
        }
        if (string.IsNullOrEmpty(r.MessageId)) return null;

        var filter = $"@SQL=\"{MessageIdProperty}\" = '{r.MessageId.Replace("'", "''")}'";
        try
        {
            foreach (var folder in SearchFolders(session))
            {
                try
                {
                    dynamic hits = folder.Items.Restrict(filter);
                    if ((int)hits.Count > 0) return hits.GetFirst();
                }
                catch (COMException) { }
            }
        }
        catch (COMException e) { log.LogWarning("folder search failed: 0x{Hr:X8}", e.HResult); }
        return null;
    }

    /// <summary>True when the mail sits in the Inbox or one of its subfolders. Compares folder paths: no climbing, no entry-id formats.</summary>
    private static bool IsInInbox(dynamic item, string inboxPath)
    {
        try
        {
            string path = item.Parent.FolderPath;
            return path.Equals(inboxPath, StringComparison.OrdinalIgnoreCase)
                   || path.StartsWith(inboxPath + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    private static string FolderName(dynamic item)
    {
        try { return (string)item.Parent.Name; }
        catch (Exception) { return ""; }
    }

    // ------------------------------------------------------------------ read-only

    /// <summary>What the mailbox looks like right now for these mails. Changes nothing.</summary>
    public Task<List<MailboxState>> StateAsync(IEnumerable<MailRef> refs) => OnSta(() =>
    {
        var session = Session();
        string inboxId = session.GetDefaultFolder(OlInbox).FolderPath;
        var result = new List<MailboxState>();
        foreach (var r in refs)
        {
            try
            {
                dynamic item = Find(session, r);
                result.Add(item == null
                    ? new MailboxState(r.Id, false, false, "", false)
                    : new MailboxState(r.Id, true, (bool)item.UnRead, FolderName(item), IsInInbox(item, inboxId)));
            }
            catch (Exception e)
            {
                log.LogWarning(e, "could not read the state of {Id}", r.Id);
                result.Add(new MailboxState(r.Id, false, false, "", false));
            }
        }
        return result;
    });

    /// <summary>Opens the mail in a normal Outlook window. Returns "ok" or the reason it could not.</summary>
    public Task<string> OpenAsync(MailRef r) => OnSta(() =>
    {
        var session = Session();
        dynamic item = Find(session, r);
        if (item == null) return "The mail was not found in Outlook (deleted, or moved to a folder that is not searched).";
        item.Display();
        try { item.GetInspector.Activate(); } catch (COMException) { }
        return "ok";
    });

    // ------------------------------------------------------------------ reply drafts (the only thing that is ever created - never sent)

    private static string ToHtml(string text)
    {
        // class=MsoNormal lets Outlook apply the mail's own default font; blank lines between paragraphs become line breaks.
        var encoded = System.Net.WebUtility.HtmlEncode(text.Replace("\r\n", "\n").Trim());
        var paragraphs = encoded.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(p => p.Replace("\n", "<br>"));
        return "<p class=\"MsoNormal\">" + string.Join("<br><br>", paragraphs) + "</p><p class=\"MsoNormal\">&nbsp;</p>";
    }

    /// <summary>
    /// Creates a reply to the given mail with the text on top and opens it in a normal Outlook window. Recipients and subject are
    /// Outlook's own Reply / Reply All: they come from the thread, never from the assistant. The draft is saved, never sent.
    /// </summary>
    public Task<string> CreateReplyDraftAsync(MailRef r, string text, bool replyAll) => OnSta(() =>
    {
        var session = Session();
        dynamic item = Find(session, r);
        if (item == null) return "The mail was not found in Outlook (deleted, or moved to a folder that is not searched).";
        dynamic reply = replyAll ? item.ReplyAll() : item.Reply();
        reply.Display();   // opening the window first lets Outlook add the signature before the text is put on top
        if ((int)reply.BodyFormat == 1)   // plain text mail
            reply.Body = text.Trim() + "\r\n\r\n" + (string)reply.Body;
        else
        {
            string html = reply.HTMLBody;
            var open = html.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
            var end = open >= 0 ? html.IndexOf('>', open) : -1;
            var block = ToHtml(text);
            reply.HTMLBody = end >= 0 ? html.Insert(end + 1, block) : block + html;
        }
        try { reply.Save(); } catch (COMException) { }
        return "ok";
    });

    // ------------------------------------------------------------------ the morning brief as a draft (saved, never sent, no window)

    /// <summary>The owner's own SMTP address, or null when Outlook does not tell: the brief is addressed to the owner and to nobody else.</summary>
    private static string? OwnAddress(dynamic session)
    {
        try
        {
            dynamic me = session.CurrentUser;
            string? smtp = null;
            try { smtp = me.AddressEntry.GetExchangeUser()?.PrimarySmtpAddress; } catch (Exception) { /* not an Exchange account */ }
            if (string.IsNullOrEmpty(smtp)) smtp = me.Address;
            return smtp is not null && smtp.Contains('@') && !smtp.StartsWith("/", StringComparison.Ordinal) ? smtp : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Saves the morning brief as a draft in the default Drafts folder, addressed to the owner. It is saved, not displayed (no window,
    /// so no dialog can block it) and never sent. The draft carries a user property "MyOfficeAssistant" so it can be recognized later.
    /// </summary>
    public Task<string> CreateBriefDraftAsync(string subject, string html, string marker) => OnSta(() =>
    {
        var session = Session();
        dynamic app = session.Application;
        dynamic mail = app.CreateItem(0);   // olMailItem
        mail.Subject = subject;
        if (OwnAddress(session) is { } own) mail.To = own;
        mail.HTMLBody = html;
        dynamic property = mail.UserProperties.Add("MyOfficeAssistant", 1);   // olText
        property.Value = "morning-brief " + marker;
        mail.Save();
        log.LogInformation("morning brief saved as a draft in Outlook: {Subject}", subject);
        return "ok";
    });

    // ------------------------------------------------------------------ changes (always on an explicit click)

    public Task<List<MailboxActionResult>> MarkReadAsync(IEnumerable<MailRef> refs) => OnSta(() =>
    {
        var session = Session();
        var list = new List<MailboxActionResult>();
        foreach (var r in refs)
        {
            try
            {
                dynamic item = Find(session, r);
                if (item == null) { list.Add(new(r.Id, false, "not found in Outlook")); continue; }
                if (!(bool)item.UnRead) { list.Add(new(r.Id, true, "already read")); continue; }
                item.UnRead = false;
                try { item.Save(); } catch (COMException) { }
                list.Add(new(r.Id, true, "marked read"));
            }
            catch (Exception e)
            {
                log.LogWarning(e, "mailbox action failed for {Id}", r.Id);
                list.Add(new(r.Id, false, $"Outlook error ({e.GetType().Name})"));
            }
        }
        return list;
    });

    public Task<List<MailboxActionResult>> ArchiveAsync(IEnumerable<MailRef> refs) => OnSta(() =>
    {
        var session = Session();
        dynamic inbox = session.GetDefaultFolder(OlInbox);
        string inboxId = inbox.FolderPath;
        dynamic archive = OutlookComMailSource.FindTopLevel(inbox.Parent, archiveFolder);
        var list = new List<MailboxActionResult>();
        if (archive == null)
            return refs.Select(r => new MailboxActionResult(r.Id, false, $"folder '{archiveFolder}' not found")).ToList();

        foreach (var r in refs)
        {
            try
            {
                dynamic item = Find(session, r);
                if (item == null) { list.Add(new(r.Id, false, "not found in Outlook")); continue; }
                // Only mail that sits in the Inbox is moved. Sent mail, drafts and anything elsewhere stay where they are.
                if (!IsInInbox(item, inboxId)) { list.Add(new(r.Id, false, "not in the Inbox - left where it is")); continue; }
                string fromFolder = item.Parent.EntryID, fromStore = item.Parent.StoreID;
                dynamic moved = item.Move(archive);
                list.Add(new(r.Id, true, "moved to Archive", (string)moved.EntryID, (string)archive.StoreID, fromFolder, fromStore));
            }
            catch (Exception e)
            {
                log.LogWarning(e, "mailbox action failed for {Id}", r.Id);
                list.Add(new(r.Id, false, $"Outlook error ({e.GetType().Name})"));
            }
        }
        return list;
    });

    /// <summary>Reverses a batch: "marked read" becomes unread again, "moved to Archive" goes back to where it came from.</summary>
    public Task<List<MailboxActionResult>> UndoAsync(IEnumerable<UndoRef> items) => OnSta(() =>
    {
        var session = Session();
        var list = new List<MailboxActionResult>();
        foreach (var u in items)
        {
            try
            {
                dynamic item = Find(session, u.Mail);
                if (item == null) { list.Add(new(u.Mail.Id, false, "not found in Outlook")); continue; }
                if (u.Detail == "marked read")
                {
                    item.UnRead = true;
                    try { item.Save(); } catch (COMException) { }
                    list.Add(new(u.Mail.Id, true, "unread again"));
                }
                else if (u.Detail == "moved to Archive" && !string.IsNullOrEmpty(u.FromFolderId))
                {
                    dynamic back = session.GetFolderFromID(u.FromFolderId, u.FromStoreId);
                    dynamic moved = item.Move(back);
                    list.Add(new(u.Mail.Id, true, "moved back", (string)moved.EntryID, (string)back.StoreID));
                }
                else list.Add(new(u.Mail.Id, false, "nothing to undo"));
            }
            catch (Exception e)
            {
                log.LogWarning(e, "undo failed for {Id}", u.Mail.Id);
                list.Add(new(u.Mail.Id, false, $"Outlook error ({e.GetType().Name})"));
            }
        }
        return list;
    });
}
