using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Only one running copy of the program per database may do the scheduled work (the morning run and the daily backup): otherwise the installed
/// app and a Visual Studio session would both run it, and you would pay for the analysis twice. Whoever holds this lock does the work.
/// The other copy still serves the page, and takes over by itself when the first one has ended. The lock is a named Windows mutex
/// per database file and Windows session; Windows releases it when the process ends, however it ends.
/// </summary>
public sealed class InstanceLock(string databasePath)
{
    private readonly string _name = "Local\\MailAssistant-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(databasePath).ToLowerInvariant())))[..16];
    private readonly object _gate = new();
    private Mutex? _mutex;

    /// <summary>True while this copy holds the lock. Asking again retries when it did not.</summary>
    public bool IsOwner
    {
        get
        {
            lock (_gate)
            {
                if (_mutex is not null) return true;
                var candidate = new Mutex(initiallyOwned: true, _name, out var created);
                if (created) { _mutex = candidate; return true; }
                candidate.Dispose();
                return false;
            }
        }
    }
}
