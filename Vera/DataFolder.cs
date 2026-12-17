/// <summary>
/// Where VERA keeps what belongs to one user: the database, reports, backups, logs and the user's own configuration files.
/// Always <c>%LOCALAPPDATA%\VERA</c> (never inside a synced or version-controlled folder: a synced, open database file gets corrupted),
/// unless <c>Assistant:DataDirectory</c> says otherwise.
/// </summary>
public static class DataFolder
{
    private const string FolderName = "VERA";

    /// <summary>
    /// <paramref name="legacyFolderName"/> (<c>Assistant:LegacyDataFolder</c>, normally unset) names the folder under %LOCALAPPDATA% of a
    /// pre-release version of this program. A database found there keeps being used, as long as there is no VERA database yet.
    /// (Checked by the database file, not by the folder: the installer creates %LOCALAPPDATA%\VERA\app, which must not hide the old data.)
    /// To move for good: end the program, rename the old folder to VERA and the database file to vera.db (vera-sample.db for sample mode).
    /// </summary>
    public static string Resolve(string? configured, string? legacyFolderName, bool realMailbox, out bool legacy)
    {
        legacy = false;
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var current = Path.Combine(root, FolderName);
        if (string.IsNullOrWhiteSpace(legacyFolderName)) return current;
        var old = Path.Combine(root, legacyFolderName);
        legacy = !File.Exists(Path.Combine(current, DatabaseFile(realMailbox, false))) && File.Exists(Path.Combine(old, DatabaseFile(realMailbox, true)));
        return legacy ? old : current;
    }

    public static string DatabaseFile(bool realMailbox, bool legacy) => (realMailbox, legacy) switch
    {
        (true, true) => "assistant-outlook.db",
        (false, true) => "assistant.db",
        (true, false) => "vera.db",
        (false, false) => "vera-sample.db"
    };
}
