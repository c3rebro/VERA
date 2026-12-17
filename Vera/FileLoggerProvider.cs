using System.Text;

/// <summary>
/// Writes the log to a daily file (logs\assistant-yyyy-MM-dd.log next to the database), kept for a number of days. The installed program
/// has no console window and the morning run works unattended, so this is where to look when something went wrong. Several
/// processes (the installed app, a Visual Studio session) may append to the same file; each line carries the process id.
/// The levels come from the usual "Logging" section of appsettings.json.
/// </summary>
public sealed class FileLoggerProvider(string directory, int keepDays) : ILoggerProvider
{
    private readonly object _gate = new();
    private readonly int _pid = Environment.ProcessId;
    private string _day = "";

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);
    public void Dispose() { }

    private void Append(string line)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var today = DateTime.Now.ToString("yyyy-MM-dd");
                if (today != _day) { _day = today; Purge(); }
                using var stream = new FileStream(Path.Combine(directory, $"assistant-{today}.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
                stream.Write(bytes, 0, bytes.Length);
            }
            catch (Exception) { /* a log must never take the program down */ }
        }
    }

    private void Purge()
    {
        foreach (var file in new DirectoryInfo(directory).GetFiles("assistant-*.log"))
            if (file.LastWriteTime < DateTime.Now.AddDays(-keepDays))
                try { file.Delete(); } catch (IOException) { }
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level != LogLevel.None;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            var text = formatter(state, exception);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{owner._pid}] {level,-11} {category}: {text}";
            if (exception is not null) line += Environment.NewLine + exception;
            owner.Append(line);
        }
    }
}
