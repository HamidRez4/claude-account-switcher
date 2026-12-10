namespace SwitcherCore;

/// <summary>
/// Where Claude Desktop keeps its data. The classic installer uses <c>%APPDATA%\Claude</c>. The Store (MSIX)
/// build uses <c>%LOCALAPPDATA%\Claude-Data\claude_&lt;publisher id&gt;</c> instead and no longer reads
/// <c>%APPDATA%\Claude</c>, so sessions written there never show up in it.
/// </summary>
public static class ClaudePaths
{
    public const string StoreDataFolder = "Claude-Data";

    static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>The classic installer's data folder, <c>%APPDATA%\Claude</c>.</summary>
    public static string LegacyDesktopDir => Path.Combine(AppData, "Claude");

    /// <summary>The Store build's data folder for this Windows user, or null when it isn't the one in use.</summary>
    public static string? StoreDesktopDir => FindStoreDir(LocalAppData);

    /// <summary>The folder the installed Claude Desktop reads its sessions, config and storage from.</summary>
    public static string DesktopDir => StoreDesktopDir ?? LegacyDesktopDir;

    public static bool IsStoreBuild => StoreDesktopDir != null;

    /// <summary>
    /// Picks <c>&lt;localAppData&gt;\Claude-Data\claude_*</c>. Its folder outlives an uninstall, so a folder whose
    /// Store package is still installed (<c>Packages\Claude_*</c>) wins; one without is used only when the classic
    /// installer isn't there either. With several, the one Claude used last.
    /// </summary>
    public static string? FindStoreDir(string localAppData)
    {
        var dataRoot = Path.Combine(localAppData, StoreDataFolder);
        List<DirectoryInfo> candidates;
        try
        {
            if (!Directory.Exists(dataRoot)) return null;
            candidates = new DirectoryInfo(dataRoot).EnumerateDirectories("claude*_*").ToList();
        }
        catch { return null; }
        if (candidates.Count == 0) return null;

        var installed = candidates.Where(d => Directory.Exists(Path.Combine(localAppData, "Packages", d.Name))).ToList();
        if (installed.Count == 0)
        {
            bool classicInstalled = Directory.Exists(Path.Combine(localAppData, "AnthropicClaude"));
            if (classicInstalled) return null;
            installed = candidates;
        }
        return installed.OrderByDescending(LastUsed).First().FullName;
    }

    static DateTime LastUsed(DirectoryInfo d)
    {
        try
        {
            var cfg = Path.Combine(d.FullName, "config.json");
            return File.Exists(cfg) ? File.GetLastWriteTimeUtc(cfg) : d.LastWriteTimeUtc;
        }
        catch { return DateTime.MinValue; }
    }

    /// <summary>Rewrites a path inside <c>%APPDATA%\Claude</c> to the same place under <see cref="DesktopDir"/>.</summary>
    public static string MapDesktopPath(string path) => MapDesktopPath(path, LegacyDesktopDir, DesktopDir);

    /// <summary>
    /// Rewrites <paramref name="path"/> when it is <paramref name="legacyDir"/> or inside it; any other path
    /// (including a sibling such as <c>%APPDATA%\ClaudeAccountSwitcher</c>) comes back unchanged.
    /// </summary>
    public static string MapDesktopPath(string path, string legacyDir, string desktopDir)
    {
        var legacy = legacyDir.TrimEnd('\\', '/');
        if (string.Equals(legacy, desktopDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return path;
        if (path.Equals(legacy, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(legacy + "\\", StringComparison.OrdinalIgnoreCase))
            return desktopDir;
        if (path.StartsWith(legacy + "\\", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(desktopDir, path[(legacy.Length + 1)..]);
        return path;
    }
}
