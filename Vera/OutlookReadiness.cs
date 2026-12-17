using System.Diagnostics;

/// <summary>
/// The real mailbox is read through the Outlook that is running in the user's session. A scheduled run must not start Outlook itself or talk to it
/// while it is still loading (COM calls hang then), so it waits until an Outlook process exists and has been up for a moment.
/// </summary>
public static class OutlookReadiness
{
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(90);

    public static bool Check(bool realMailbox, out string reason)
    {
        reason = "";
        if (!realMailbox) return true;
        var processes = Process.GetProcessesByName("OUTLOOK");
        try
        {
            if (processes.Length == 0) { reason = "Waiting for Outlook to be started."; return false; }
            try
            {
                if (DateTime.Now - processes.Min(p => p.StartTime) < SettleTime) { reason = "Outlook is still starting."; return false; }
            }
            catch (Exception) { /* start time not readable: go on */ }
            return true;
        }
        finally { foreach (var p in processes) p.Dispose(); }
    }
}
