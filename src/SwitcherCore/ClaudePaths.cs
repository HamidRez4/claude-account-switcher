using System.Text.Json.Nodes;

namespace SwitcherCore;

/// <summary>
/// One Claude Desktop data folder with its own session list. Normal Claude is one; an inference-gateway
/// (third-party) setup runs as a separate profile in <c>Claude-3p</c>, with its own accounts and sessions.
/// </summary>
public sealed record DesktopProfile(string Id, string Name, string DataDir, bool IsGateway)
{
    public string SessionsRoot => Path.Combine(DataDir, "claude-code-sessions");
}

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

    public const string GatewayDataFolder = "Claude-3p";

    /// <summary>
    /// Every Desktop profile that has sessions: normal Claude first, then any inference-gateway profile.
    /// <paramref name="sessionsRootOverride"/> (a <c>claude-code-sessions</c> folder) replaces normal Claude's.
    /// </summary>
    public static IReadOnlyList<DesktopProfile> Profiles(string? sessionsRootOverride = null)
    {
        var mainDir = string.IsNullOrWhiteSpace(sessionsRootOverride)
            ? DesktopDir
            : Path.GetDirectoryName(Path.GetFullPath(sessionsRootOverride).TrimEnd('\\', '/')) ?? DesktopDir;
        var list = new List<DesktopProfile> { new("main", "Claude", mainDir, false) };
        foreach (var dir in FindGatewayDirs(LocalAppData, AppData))
        {
            if (list.Any(p => string.Equals(p.DataDir, dir, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(new DesktopProfile(list.Count == 1 ? "gateway" : "gateway" + list.Count, "Gateway", dir, true));
        }
        return list;
    }

    /// <summary>Gateway profile folders (<c>Claude-3p</c>) that hold a session list.</summary>
    public static IEnumerable<string> FindGatewayDirs(string localAppData, string appData)
    {
        foreach (var root in new[] { localAppData, appData })
        {
            var dir = Path.Combine(root, GatewayDataFolder);
            if (Directory.Exists(Path.Combine(dir, "claude-code-sessions"))) yield return dir;
        }
    }

    /// <summary>
    /// Name and address of the gateway config a profile uses, from <c>configLibrary</c>, e.g.
    /// ("Default", "localhost:3000"). Only those two values are read; the API key is never touched.
    /// </summary>
    public static (string? Name, string? Address) ReadGatewayLabel(string dataDir)
    {
        try
        {
            var lib = Path.Combine(dataDir, "configLibrary");
            var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(lib, "_meta.json")));
            var id = meta?["appliedId"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return (null, null);
            string? name = null;
            if (meta?["entries"] is JsonArray entries)
                foreach (var e in entries)
                    if (e?["id"]?.GetValue<string>() == id) name = e["name"]?.GetValue<string>();

            string? address = null;
            var cfgFile = Path.Combine(lib, id + ".json");
            if (File.Exists(cfgFile) && JsonNode.Parse(File.ReadAllText(cfgFile)) is JsonObject cfg &&
                cfg["inferenceGatewayBaseUrl"] is JsonValue v && v.TryGetValue<string>(out var url))
                address = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Authority : url;
            return (name, address);
        }
        catch { return (null, null); }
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
