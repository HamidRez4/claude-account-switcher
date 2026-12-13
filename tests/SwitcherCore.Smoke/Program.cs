// Smoke test for SwitcherCore.
//   1) Reads the real claude-code-sessions folder (read only) and prints what it finds.
//   2) Copies that folder to a temp dir and runs copy/move transfers there, checking the results.
// With --fixture (or when there is no real folder, e.g. on CI) it builds a fake two-account tree instead.
// Usage: dotnet run --project tests/SwitcherCore.Smoke [-- [--fixture] [<workDir>]]
//        dotnet run --project tests/SwitcherCore.Smoke -- --real-backup <workDir> [--password <pw>] [--keep]
//        (full real-data round trip, see RealBackupCheck.cs)
using SwitcherCore;

if (args.Length >= 2 && args[0] == "--real-backup")
{
    var pwAt = Array.IndexOf(args, "--password");
    return RealBackupCheck.Run(args[1], pwAt >= 0 && pwAt + 1 < args.Length ? args[pwAt + 1] : null, args.Contains("--keep"));
}

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + what);
    if (!ok) failures++;
}

var useFixture = args.Contains("--fixture");
var workArg = args.FirstOrDefault(a => !a.StartsWith("--"));
var realRoot = SessionStore.DefaultRoot;
if (!useFixture && SessionStore.Load(realRoot).Count < 2)
{
    Console.WriteLine($"No two accounts under {realRoot}; using a generated fixture.");
    useFixture = true;
}

var work = workArg ?? Path.Combine(Path.GetTempPath(), "cas-smoke-" + Guid.NewGuid().ToString("N")[..8]);
if (Directory.Exists(work)) Directory.Delete(work, true);
if (useFixture)
{
    realRoot = Path.Combine(work, "fixture-source");
    BuildFixture(realRoot);
}

Console.WriteLine($"== Reading {realRoot}");
var accounts = SessionStore.Load(realRoot);
if (!useFixture)
{
    var settings = AppSettings.Load(); // read only: Resolve changes it in memory, the test never saves it
    AccountResolver.Resolve(accounts, settings);
}
foreach (var a in accounts)
{
    Console.WriteLine($"  {a.Uuid}  email={a.Identity.Email ?? "?"}  name={a.Identity.DisplayName ?? "-"}  src={a.Identity.Source ?? "-"}" +
                      $"  desktop={a.IsDesktopActive} cli={a.IsCliActive}");
    foreach (var s in a.Spaces)
    {
        Console.WriteLine($"     org {s.OrgUuid}: {s.Sessions.Count} sessions, {s.TombstoneIds.Count} tombstones, {s.ArchivedIds.Count} archived" +
                          (s == a.PrimarySpace ? "  [primary]" : ""));
        foreach (var x in s.Sessions.Take(3))
            Console.WriteLine($"        {x.LastActivityAt:yyyy-MM-dd HH:mm}  {x.Title}  ({x.ProjectName})");
    }
}
Check(accounts.Count >= 2, "found at least two accounts");
if (!useFixture) Check(accounts.All(a => a.Identity.Email != null), "every account has an email");
if (!useFixture)
{
    // Every Desktop profile, gateway included (read only).
    var everyProfile = SessionStore.LoadAll();
    AccountResolver.Resolve(everyProfile, AppSettings.Load());
    foreach (var a in everyProfile.Where(a => a.IsGateway))
        Console.WriteLine($"  gateway {a.Uuid}  label={a.Identity.DisplayName}  {a.Identity.OrganizationName}  sessions={a.SessionCount}  data={a.Profile!.DataDir}");
    Check(everyProfile.Where(a => !a.IsGateway).All(a => a.Identity.Email != null), "every non-gateway account in every profile has an email");
    Check(everyProfile.Where(a => a.IsGateway).All(a => a.Identity.DisplayName != null), "every gateway account has a label");
}
if (accounts.Count < 2) return 1;

// ---- transfer tests on a copy -------------------------------------------------------------
var root = Path.Combine(work, "claude-code-sessions");
var backups = Path.Combine(work, "backups");
CopyDir(realRoot, root);
Console.WriteLine($"\n== Transfer tests in {root}");

List<Account> Reload() => SessionStore.Load(root);
var acc = Reload();
var A = acc.OrderByDescending(a => a.SessionCount).First().PrimarySpace!;
var B = acc.First(a => a.Uuid != A.AccountUuid).PrimarySpace!;
Console.WriteLine($"  A = {A.AccountUuid[..8]}/{A.OrgUuid[..8]} ({A.Sessions.Count})   B = {B.AccountUuid[..8]}/{B.OrgUuid[..8]} ({B.Sessions.Count})");

// 1) Copy a session B doesn't have, after planting a tombstone for it in B.
var missing = A.Sessions.FirstOrDefault(s => B.Find(s.Id) == null);
if (missing != null)
{
    File.WriteAllText(Path.Combine(B.DirectoryPath, "deleted_" + missing.Id), "1793729006063");
    var r = TransferService.Transfer(A, B, new[] { missing }, TransferMode.Copy, ConflictPolicy.OverwriteIfNewer, backups);
    var b2 = SessionStore.LoadSpace(B.AccountUuid, B.OrgUuid, B.DirectoryPath);
    Check(r.Created == 1 && r.Errors.Count == 0, $"copy new session '{missing.Title}' → created");
    Check(b2.Find(missing.Id) != null, "target now lists it");
    Check(!b2.TombstoneIds.Contains(missing.Id), "target tombstone was cleared");
    Check(File.Exists(missing.FilePath), "copy kept the source file");
    Check(File.ReadAllBytes(missing.FilePath).SequenceEqual(File.ReadAllBytes(Path.Combine(B.DirectoryPath, missing.FileName))), "bytes identical");
    Check(r.BackupPath != null && File.Exists(Path.Combine(r.BackupPath, "manifest.json")), "backup manifest written");
    Check(r.BackupPath != null && Directory.EnumerateFiles(r.BackupPath, "deleted_" + missing.Id, SearchOption.AllDirectories).Any(), "tombstone backed up");
}
else Console.WriteLine("  (skip) every A session already exists in B");

// 2) Same session again → policy behaviour.
acc = Reload();
A = acc.First(a => a.Uuid == A.AccountUuid).Spaces.First(s => s.OrgUuid == A.OrgUuid);
B = acc.First(a => a.Uuid == B.AccountUuid).Spaces.First(s => s.OrgUuid == B.OrgUuid);
var shared = A.Sessions.First(s => B.Find(s.Id) != null);
Check(TransferService.Compare(shared, B) is TargetState.Same or TargetState.SourceNewer or TargetState.TargetNewer, "compare detects existing copy");
var r2 = TransferService.Transfer(A, B, new[] { shared }, TransferMode.Copy, ConflictPolicy.Skip, backups);
Check(r2.Skipped == 1 && r2.Transferred == 0, "Skip policy skips existing");

// 3) Make the target copy older, then OverwriteIfNewer should replace it and back it up.
var bFile = Path.Combine(B.DirectoryPath, shared.FileName);
var json = File.ReadAllText(bFile);
var older = System.Text.RegularExpressions.Regex.Replace(json, "\"lastActivityAt\":\\d+", "\"lastActivityAt\":1000");
File.WriteAllText(bFile, older);
B = SessionStore.LoadSpace(B.AccountUuid, B.OrgUuid, B.DirectoryPath);
Check(TransferService.Compare(shared, B) == TargetState.SourceNewer, "older target copy detected as SourceNewer");
var r3 = TransferService.Transfer(A, B, new[] { shared }, TransferMode.Copy, ConflictPolicy.OverwriteIfNewer, backups);
Check(r3.Overwritten == 1, "OverwriteIfNewer replaced the older copy");
Check(r3.BackupPath != null && Directory.EnumerateFiles(r3.BackupPath, shared.FileName, SearchOption.AllDirectories)
          .Any(f => File.ReadAllText(f).Contains("\"lastActivityAt\":1000")), "replaced copy is in the backup");

// 4) Move a session from B to A (one A doesn't have, or any), with archived state.
acc = Reload();
A = acc.First(a => a.Uuid == A.AccountUuid).Spaces.First(s => s.OrgUuid == A.OrgUuid);
B = acc.First(a => a.Uuid == B.AccountUuid).Spaces.First(s => s.OrgUuid == B.OrgUuid);
var toMove = B.Sessions.FirstOrDefault(s => A.Find(s.Id) == null && s.IsArchived)
             ?? B.Sessions.FirstOrDefault(s => A.Find(s.Id) == null)
             ?? B.Sessions.First();
var r4 = TransferService.Transfer(B, A, new[] { toMove }, TransferMode.Move, ConflictPolicy.OverwriteIfNewer, backups);
var a4 = SessionStore.LoadSpace(A.AccountUuid, A.OrgUuid, A.DirectoryPath);
var b4 = SessionStore.LoadSpace(B.AccountUuid, B.OrgUuid, B.DirectoryPath);
Check(r4.Errors.Count == 0, "move had no errors " + string.Join("; ", r4.Errors));
Check(a4.Find(toMove.Id) != null, $"moved '{toMove.Title}' is in A");
Check(b4.Find(toMove.Id) == null, "moved session gone from B");
Check(!File.Exists(toMove.FilePath), "source file deleted");
if (toMove.IsArchived)
{
    Check(a4.ArchivedIds.Contains("local_" + toMove.Id), "archived state carried to A's index");
    Check(!b4.ArchivedIds.Contains("local_" + toMove.Id), "removed from B's archive index");
}
Check(r4.BackupPath != null && Directory.EnumerateFiles(r4.BackupPath, toMove.FileName, SearchOption.AllDirectories).Any(), "moved source backed up");

// 5) Same folder is refused.
var r5 = TransferService.Transfer(A, A, A.Sessions.Take(1), TransferMode.Move, ConflictPolicy.AlwaysOverwrite, backups);
Check(r5.Errors.Count == 1 && r5.Transferred == 0, "same source and target refused");

// 6) Real tree untouched.
var again = SessionStore.Load(realRoot);
Check(again.Sum(a => a.SessionCount) == accounts.Sum(a => a.SessionCount), "real sessions folder unchanged");

// ---- full backup / restore round trip (sandboxed roots) -----------------------------------
Console.WriteLine("\n== Backup / restore");
{
    var bw = Path.Combine(work, "backup-test");
    var fakeClaude = Path.Combine(bw, "src", ".claude");
    var fakeDesktop = Path.Combine(bw, "src", "Claude");
    Directory.CreateDirectory(Path.Combine(fakeClaude, "projects", "E--Project-demo"));
    Directory.CreateDirectory(Path.Combine(fakeClaude, "debug"));
    Directory.CreateDirectory(Path.Combine(fakeDesktop, "Cache"));
    File.WriteAllText(Path.Combine(fakeClaude, "projects", "E--Project-demo", "abc.jsonl"), "{\"type\":\"user\",\"text\":\"سلام\"}\n");
    File.WriteAllText(Path.Combine(fakeClaude, "CLAUDE.md"), "- be nice");
    File.WriteAllText(Path.Combine(fakeClaude, ".credentials.json"), "{\"secret\":1}");
    File.WriteAllText(Path.Combine(fakeClaude, "debug", "log.txt"), "noise");
    File.WriteAllText(Path.Combine(fakeDesktop, "config.json"), "{\"oauth:tokenCache\":\"OLD-PC\",\"theme\":\"dark\"}");
    File.WriteAllText(Path.Combine(fakeDesktop, "buddy-tokens.json"), "{}");
    File.WriteAllText(Path.Combine(fakeDesktop, "Cache", "blob"), "cache");

    var scans = new List<ItemScan>
    {
        BackupService.Scan(BackupService.FindItem("desktop-sessions")!, root),
        BackupService.Scan(BackupService.FindItem("cli-data")!, fakeClaude),
        BackupService.Scan(BackupService.FindItem("desktop-data")!, fakeDesktop),
    };
    var cliScan = scans[1];
    Check(cliScan.Files.Any(f => f.Relative.EndsWith("abc.jsonl")) && cliScan.Files.Any(f => f.Relative == "CLAUDE.md"), "cli-data scan has transcripts and CLAUDE.md");
    Check(!cliScan.Files.Any(f => f.Relative.StartsWith("debug") || f.Relative == ".credentials.json"), "cli-data scan skips debug and credentials");
    Check(scans[2].Files.Count == 1 && scans[2].Files[0].Relative == "config.json", "desktop-data scan skips cache and token files");

    var zip = Path.Combine(bw, "out", "backup.zip");
    int reports = 0;
    var res = BackupService.Create(zip, scans, "test", new SyncProgress(_ => reports++));
    Check(File.Exists(zip) && !File.Exists(zip + ".partial"), "zip written, no .partial left");
    Check(res.Files == scans.Sum(x => x.Files.Count) && res.Skipped.Count == 0, $"all {res.Files} files stored");
    Check(reports > 0, "progress reported");
    var man = BackupService.ReadManifest(zip);
    Check(man.Items.Count == 3 && man.AppVersion == "test", "manifest lists 3 items");

    var dest = Path.Combine(bw, "restored");
    string RootFor(ManifestItem i) => Path.Combine(dest, i.Id);
    var all = man.Items.Select(i => i.Id).ToHashSet();
    var safety = Path.Combine(bw, "safety");

    var rr1 = BackupService.Restore(zip, all, RestoreMode.BackupWins, safety, null, default, RootFor);
    Check(rr1.Written == res.Files && rr1.Errors.Count == 0 && rr1.SafetyDir == null, $"fresh restore wrote {rr1.Written} files");
    var restoredJsonl = Path.Combine(dest, "cli-data", "projects", "E--Project-demo", "abc.jsonl");
    Check(File.ReadAllText(restoredJsonl).Contains("سلام"), "transcript content (unicode) intact");
    var sessCount = SessionStore.Load(Path.Combine(dest, "desktop-sessions")).Sum(a => a.SessionCount);
    Check(sessCount == SessionStore.Load(root).Sum(a => a.SessionCount), "restored sessions tree loads with same session count");

    var rr2 = BackupService.Restore(zip, all, RestoreMode.BackupWins, safety, null, default, RootFor);
    Check(rr2.Unchanged == res.Files && rr2.Written + rr2.Replaced == 0, "second restore sees everything unchanged");

    File.WriteAllText(restoredJsonl, "local edit");
    var rr3 = BackupService.Restore(zip, new HashSet<string> { "cli-data" }, RestoreMode.OnlyMissing, safety, null, default, RootFor);
    Check(rr3.KeptExisting > 0 && File.ReadAllText(restoredJsonl) == "local edit", "OnlyMissing keeps local file");
    var rr4 = BackupService.Restore(zip, new HashSet<string> { "cli-data" }, RestoreMode.BackupWins, safety, null, default, RootFor);
    Check(rr4.Replaced == 1 && File.ReadAllText(restoredJsonl).Contains("سلام"), "BackupWins replaces changed file");
    Check(rr4.SafetyDir != null && File.ReadAllText(Path.Combine(rr4.SafetyDir, "cli-data", "projects", "E--Project-demo", "abc.jsonl")) == "local edit",
          "replaced file saved to safety folder");

    // config.json keeps this PC's sign-in cache.
    var cfg = Path.Combine(dest, "desktop-data", "config.json");
    File.WriteAllText(cfg, "{\"oauth:tokenCache\":\"NEW-PC\",\"theme\":\"light\"}");
    BackupService.Restore(zip, new HashSet<string> { "desktop-data" }, RestoreMode.BackupWins, safety, null, default, RootFor);
    var cfgText = File.ReadAllText(cfg);
    Check(cfgText.Contains("NEW-PC") && !cfgText.Contains("OLD-PC") && cfgText.Contains("dark"), "config.json restored but keeps current oauth keys");

    // A crafted zip can't write outside the target folder.
    var evilZip = Path.Combine(bw, "evil.zip");
    using (var z = System.IO.Compression.ZipFile.Open(evilZip, System.IO.Compression.ZipArchiveMode.Create))
    {
        using (var w = new StreamWriter(z.CreateEntry("cli-data/../../escaped.txt").Open())) w.Write("x");
        using (var w = new StreamWriter(z.CreateEntry(BackupService.ManifestName).Open()))
            w.Write("{\"Format\":1,\"Items\":[{\"Id\":\"cli-data\",\"RootTemplate\":\"x\",\"Files\":1}]}");
    }
    var evilDest = Path.Combine(bw, "evil-dest", "inner");
    var rr5 = BackupService.Restore(evilZip, new HashSet<string> { "cli-data" }, RestoreMode.BackupWins, safety, null, default, _ => evilDest);
    Check(rr5.Errors.Count == 1 && !File.Exists(Path.Combine(bw, "escaped.txt")) && !File.Exists(Path.Combine(bw, "evil-dest", "escaped.txt")),
          "path traversal entry rejected");

    // Cancelling a backup leaves no zip behind.
    var cts = new CancellationTokenSource();
    cts.Cancel();
    var cancelled = Path.Combine(bw, "out", "cancelled.zip");
    try { BackupService.Create(cancelled, scans, "test", null, cts.Token); Check(false, "cancel throws"); }
    catch (OperationCanceledException) { Check(!File.Exists(cancelled) && !File.Exists(cancelled + ".partial"), "cancelled backup leaves no file"); }

    // ---- password-protected backup ----
    Console.WriteLine("\n== Encrypted backup");
    using (var z = System.IO.Compression.ZipFile.OpenRead(zip))
    using (var r = new StreamReader(z.GetEntry(BackupService.ManifestName)!.Open()))
        Check(man.Format == 1 && !man.Encrypted && !r.ReadToEnd().Contains("Encrypted"), "plain backup keeps manifest format 1");

    Check(BackupService.PasswordProblem("short1!") != null, "password under 8 characters refused");
    Check(BackupService.PasswordProblem("رمز-عبور-طولانی") != null, "non-English password refused");
    Check(BackupService.PasswordProblem("Correct horse 9!") == null, "English password with spaces and symbols accepted");
    var weak = Path.Combine(bw, "out", "weak.zip");
    try { BackupService.Create(weak, scans, "test", null, default, "short"); Check(false, "weak password throws"); }
    catch (ArgumentException) { Check(!File.Exists(weak), "weak password refused before writing"); }

    const string pw = "Smoke-Test pass 42";
    var encZip = Path.Combine(bw, "out", "encrypted.zip");
    var encRes = BackupService.Create(encZip, scans, "test", null, default, pw);
    Check(encRes.Files == res.Files && encRes.Skipped.Count == 0, $"encrypted backup stored all {encRes.Files} files");
    var encMan = BackupService.ReadManifest(encZip);
    Check(encMan.Encrypted && encMan.Format == 2 && encMan.Items.Count == 3, "manifest readable without the password, marked encrypted");
    List<ICSharpCode.SharpZipLib.Zip.ZipEntry> encEntries;
    using (var sz = new ICSharpCode.SharpZipLib.Zip.ZipFile(encZip))
        encEntries = sz.Cast<ICSharpCode.SharpZipLib.Zip.ZipEntry>().ToList();
    Check(encEntries.Where(e => e.Name != BackupService.ManifestName).All(e => e.IsCrypted && e.AESKeySize == 256) &&
          !encEntries.Single(e => e.Name == BackupService.ManifestName).IsCrypted, "every file is AES-256, the manifest is not");
    Check(BackupService.CheckPassword(encZip, pw) && !BackupService.CheckPassword(encZip, "Wrong-password-1"), "CheckPassword tells right from wrong");
    Check(BackupService.CheckPassword(zip, "anything at all"), "CheckPassword is true for a plain backup");

    var encDest = Path.Combine(bw, "restored-enc");
    var encSafety = Path.Combine(bw, "safety-enc");
    string EncRootFor(ManifestItem i) => Path.Combine(encDest, i.Id);
    foreach (var bad in new[] { null, "Wrong-password-1" })
    {
        var label = bad == null ? "missing" : "wrong";
        try
        {
            BackupService.Restore(encZip, all, RestoreMode.BackupWins, encSafety, null, default, EncRootFor, bad);
            Check(false, $"{label} password throws");
        }
        catch (BackupPasswordException)
        {
            Check(!Directory.Exists(encDest) && !Directory.Exists(encSafety), $"{label} password: nothing written");
        }
    }

    var rr6 = BackupService.Restore(encZip, all, RestoreMode.BackupWins, encSafety, null, default, EncRootFor, pw);
    Check(rr6.Written == encRes.Files && rr6.Errors.Count == 0, $"encrypted restore wrote {rr6.Written} files");
    Check(scans.All(s => s.Files.All(f => File.ReadAllBytes(f.FullPath).AsSpan()
                                         .SequenceEqual(File.ReadAllBytes(Path.Combine(encDest, s.Item.Id, f.Relative))))),
          "encrypted restore matches the source byte for byte");
    var rr7 = BackupService.Restore(encZip, all, RestoreMode.BackupWins, encSafety, null, default, EncRootFor, pw);
    Check(rr7.Unchanged == encRes.Files, "second encrypted restore sees everything unchanged");

    // A damaged encrypted file is reported, its target left alone, and no temp file stays behind.
    var tampered = Path.Combine(bw, "out", "tampered.zip");
    File.Copy(encZip, tampered);
    var victim = encEntries.Where(e => e.IsCrypted && e.CompressedSize > 28).MaxBy(e => e.CompressedSize)!;
    using (var fs = new FileStream(tampered, FileMode.Open, FileAccess.ReadWrite))
    {
        var head = new byte[30];
        fs.Position = victim.Offset;
        fs.ReadExactly(head);
        long data = victim.Offset + 30 + BitConverter.ToUInt16(head, 26) + BitConverter.ToUInt16(head, 28);
        fs.Position = data + 18 + (victim.CompressedSize - 28) / 2; // past salt + verifier, inside the encrypted data
        int b = fs.ReadByte();
        fs.Position--;
        fs.WriteByte((byte)(b ^ 0x5A));
    }
    var tDest = Path.Combine(bw, "restored-tampered");
    var rr8 = BackupService.Restore(tampered, all, RestoreMode.BackupWins, encSafety, null, default, i => Path.Combine(tDest, i.Id), pw);
    var victimSlash = victim.Name.IndexOf('/');
    var victimFile = Path.Combine(tDest, victim.Name[..victimSlash], victim.Name[(victimSlash + 1)..].Replace('/', '\\'));
    Check(rr8.Errors.Count == 1 && rr8.Written == encRes.Files - 1 && !File.Exists(victimFile), "damaged encrypted file reported and not written");
    Check(!Directory.EnumerateFiles(tDest, "*.cas-tmp", SearchOption.AllDirectories).Any(), "no temp file left after a damaged entry");
}

// ---- where Claude Desktop keeps its data (classic install vs Store build) ----------------
Console.WriteLine("\n== Desktop data folder");
{
    var la = Path.Combine(work, "fake-localappdata");
    Directory.CreateDirectory(la);
    Check(ClaudePaths.FindStoreDir(la) == null, "no Claude-Data: classic folder is used");

    var store = Path.Combine(la, "Claude-Data", "claude_pzs8sxrjxfjjc");
    Directory.CreateDirectory(store);
    Directory.CreateDirectory(Path.Combine(la, "AnthropicClaude"));
    Check(ClaudePaths.FindStoreDir(la) == null, "leftover Claude-Data with the classic app installed: classic folder is used");

    Directory.CreateDirectory(Path.Combine(la, "Packages", "Claude_pzs8sxrjxfjjc"));
    Check(string.Equals(ClaudePaths.FindStoreDir(la), store, StringComparison.OrdinalIgnoreCase), "Store package installed: Claude-Data folder is used");

    var legacy = @"C:\Users\x\AppData\Roaming\Claude";
    Check(ClaudePaths.MapDesktopPath(legacy + @"\claude-code-sessions", legacy, store) == Path.Combine(store, "claude-code-sessions"), "sessions path maps into the Store folder");
    Check(ClaudePaths.MapDesktopPath(legacy, legacy, store) == store, "Desktop root maps to the Store folder");
    Check(ClaudePaths.MapDesktopPath(legacy + "AccountSwitcher", legacy, store) == legacy + "AccountSwitcher", "ClaudeAccountSwitcher folder is not remapped");
    Check(ClaudePaths.MapDesktopPath(legacy + @"\x", legacy, legacy) == legacy + @"\x", "classic install: nothing remapped");
}

// ---- inference-gateway profile (Claude-3p) ------------------------------------------------
Console.WriteLine("\n== Gateway profile");
{
    var gw = Path.Combine(work, "gateway-test");
    var la = Path.Combine(gw, "Local");
    var ra = Path.Combine(gw, "Roaming");
    Directory.CreateDirectory(la);
    Directory.CreateDirectory(ra);
    Check(!ClaudePaths.FindGatewayDirs(la, ra).Any(), "no Claude-3p: no gateway profile");
    Directory.CreateDirectory(Path.Combine(la, "Claude-3p"));
    Check(!ClaudePaths.FindGatewayDirs(la, ra).Any(), "Claude-3p without sessions folder is ignored");

    var gwData = Path.Combine(la, "Claude-3p");
    const string gwAcc = "d3e976e3-0000-4000-8000-000000000001", gwOrg = "00000000-0000-4000-8000-000000000001";
    var gwSpaceDir = Path.Combine(gwData, "claude-code-sessions", gwAcc, gwOrg);
    Directory.CreateDirectory(gwSpaceDir);
    Check(ClaudePaths.FindGatewayDirs(la, ra).SequenceEqual(new[] { gwData }), "Claude-3p with sessions is found");

    var lib = Path.Combine(gwData, "configLibrary");
    Directory.CreateDirectory(lib);
    File.WriteAllText(Path.Combine(lib, "_meta.json"), "{\"appliedId\":\"abc\",\"entries\":[{\"id\":\"abc\",\"name\":\"Default\"}]}");
    File.WriteAllText(Path.Combine(lib, "abc.json"),
        "{\"inferenceGatewayBaseUrl\":\"http://localhost:3000/\",\"inferenceGatewayApiKey\":\"SECRET-KEY-123\",\"inferenceProvider\":\"gateway\"}");
    var (cfgName, address) = ClaudePaths.ReadGatewayLabel(gwData);
    Check(cfgName == "Default" && address == "localhost:3000", $"gateway label read ({cfgName}, {address})");
    Check(!$"{cfgName}{address}".Contains("SECRET"), "gateway API key is not read into the label");
    File.WriteAllText(Path.Combine(lib, "_meta.json"), "{\"appliedId\":\"..\\\\..\\\\x\"}");
    Check(ClaudePaths.ReadGatewayLabel(gwData) == (null, null), "a path in appliedId is refused");

    // Move a session from a normal account into the gateway account, where an older copy of it exists.
    acc = Reload();
    var mainSpace = acc.OrderByDescending(a => a.SessionCount).First().PrimarySpace!;
    var session = mainSpace.Sessions.First();
    var gwOld = File.ReadAllText(session.FilePath);
    gwOld = System.Text.RegularExpressions.Regex.Replace(gwOld, "\"lastActivityAt\":\\d+", "\"lastActivityAt\":1000");
    File.WriteAllText(Path.Combine(gwSpaceDir, session.FileName), gwOld);
    var gwSpace = SessionStore.LoadSpace(gwAcc, gwOrg, gwSpaceDir);
    Check(TransferService.Compare(session, gwSpace) == TargetState.SourceNewer, "gateway's older copy detected");

    var srcBytes = File.ReadAllBytes(session.FilePath);
    var rg = TransferService.Transfer(mainSpace, gwSpace, new[] { session }, TransferMode.Move, ConflictPolicy.OverwriteIfNewer, backups);
    Check(rg.Errors.Count == 0 && rg.Overwritten == 1 && rg.RemovedFromSource == 1, "cross-profile move replaced the gateway copy and removed the source");
    Check(File.ReadAllBytes(Path.Combine(gwSpaceDir, session.FileName)).SequenceEqual(srcBytes), "gateway now has the source bytes");
    var backedUp = rg.BackupPath == null ? Array.Empty<string>()
        : Directory.GetFiles(rg.BackupPath, session.FileName, SearchOption.AllDirectories);
    Check(backedUp.Length == 2, $"both copies backed up, not one over the other ({backedUp.Length})");
    Check(backedUp.Any(f => File.ReadAllText(f).Contains("\"lastActivityAt\":1000")) &&
          backedUp.Any(f => File.ReadAllBytes(f).SequenceEqual(srcBytes)), "backup holds the old gateway copy and the moved source");
    Check(backedUp.Any(f => f.Contains(Path.Combine("Claude-3p", "claude-code-sessions"))), "gateway copy is filed under Claude-3p");
}

Console.WriteLine(failures == 0 ? "\nALL PASSED" : $"\n{failures} FAILED");
try { if (workArg == null) Directory.Delete(work, true); } catch { }
return failures == 0 ? 0 : 1;

// Two accounts sharing some sessions, with an archived one and a tombstone, like a real tree.
static void BuildFixture(string root)
{
    const string accA = "aaaaaaaa-0000-4000-8000-000000000001", orgA = "aaaaaaaa-0000-4000-8000-0000000000a1";
    const string accB = "bbbbbbbb-0000-4000-8000-000000000002", orgB = "bbbbbbbb-0000-4000-8000-0000000000b1";
    var dirA = Path.Combine(root, accA, orgA);
    var dirB = Path.Combine(root, accB, orgB);
    Directory.CreateDirectory(dirA);
    Directory.CreateDirectory(dirB);
    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    void Session(string dir, string id, string title, long last, bool archived = false) =>
        File.WriteAllText(Path.Combine(dir, $"local_{id}.json"),
            $$"""{"sessionId":"local_{{id}}","cliSessionId":"{{Guid.NewGuid()}}","cwd":"C:/Projects/{{title.Replace(' ', '-')}}","createdAt":{{last - 3600000}},"lastActivityAt":{{last}},"model":"claude-test","isArchived":{{(archived ? "true" : "false")}},"title":"{{title}}"}""");

    string Id(int n) => $"00000000-0000-4000-8000-{n:D12}";
    Session(dirA, Id(1), "Only in A", now - 1000);
    Session(dirA, Id(2), "Shared", now - 2000);
    Session(dirB, Id(2), "Shared", now - 2000);
    Session(dirA, Id(3), "Shared newer in B", now - 5000);
    Session(dirB, Id(3), "Shared newer in B", now - 100);
    Session(dirB, Id(4), "Archived only in B", now - 3000, archived: true);
    Session(dirB, Id(5), "Only in B", now - 4000);
    File.WriteAllText(Path.Combine(dirB, "archived-sessions.idx"), $$"""{"v":1,"archived":["local_{{Id(4)}}"]}""");
    File.WriteAllText(Path.Combine(dirA, "deleted_" + Id(9)), now.ToString());
}

static void CopyDir(string from, string to)
{
    Directory.CreateDirectory(to);
    foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
    foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
}

sealed class SyncProgress(Action<BackupProgress> a) : IProgress<BackupProgress>
{
    public void Report(BackupProgress value) => a(value);
}
