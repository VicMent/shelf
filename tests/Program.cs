// Run: dotnet run --project tests [all|move|git|part of a test name] [storage folder]. Tests are independent and can run side by side.
// Only touches its own new folders: one in Temp, and "<storage folder>\run-<id>" when a storage folder is given (e.g. on the SSD).
using System.Security.Cryptography;
using Shelf;

string id = Guid.NewGuid().ToString("N")[..8];
string box = Path.Combine(Path.GetTempPath(), "shelf-tests-" + id);
string only = args.ElementAtOrDefault(0) ?? "all", group = "move";
string store = args.Length > 1 ? Path.Combine(args[1], "run-" + id) : Path.Combine(box, "drive", "Shelf");
int failed = 0;
bool hasWizTree = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WizTree", "WizTree64.exe"));
Directory.CreateDirectory(box);
Directory.CreateDirectory(store);

await Test("round trip keeps every file, attribute and date", async () =>
{
    string p = Dummy("Héllo wörld 项目");
    File.WriteAllText(Path.Combine(p, "readonly.txt"), "x"); File.SetLastWriteTimeUtc(Path.Combine(p, "readonly.txt"), new DateTime(2022, 2, 3, 4, 5, 6, DateTimeKind.Utc)); File.SetAttributes(Path.Combine(p, "readonly.txt"), FileAttributes.ReadOnly);
    File.WriteAllText(Path.Combine(p, "hidden.txt"), "x"); File.SetAttributes(Path.Combine(p, "hidden.txt"), FileAttributes.Hidden);
    string deep = Path.Combine(p, string.Join('\\', Enumerable.Repeat("a-rather-long-folder-name", 10)));
    Directory.CreateDirectory(deep); File.WriteAllText(Path.Combine(deep, "deep.txt"), "deep");
    // An even second: the SSD (exFAT) can't store anything finer than 2 seconds.
    foreach (var f in new DirectoryInfo(p).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Where(f => !f.IsReadOnly)) f.LastWriteTimeUtc = new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc);
    var before = Print(p);
    var s = new Storage(store);
    Equal(null, await s.Store(p, 5, 6, DateTime.Now, null, default));
    True(!Path.Exists(p), "original is gone from the PC");
    var stored = s.Stored().Single(x => x.Info.OriginalPath == p);
    Equal(before, Print(stored.Folder));
    Equal(null, await s.BringBack(stored, null, default));
    Equal(before, Print(p));
    True(!s.Stored().Any(x => x.Info.OriginalPath == p), "nothing left on the SSD");
    Equal(0, Directory.GetFileSystemEntries(store).Length);
});

await Test("progress runs from 0 to 1", async () =>
{
    string p = Dummy("progress");
    var seen = new List<double>();
    await Transfer.Run(p, Path.Combine(store, "progress"), new Direct<TransferProgress>(x => { lock (seen) seen.Add(x.Fraction); }), default);
    True(Math.Abs(seen.Last() - 1) < 1e-9 && seen.All(f => f is >= 0 and <= 1), "fractions " + string.Join(' ', seen.TakeLast(3)));
});

await Test("project in use is refused and left alone", async () =>
{
    string p = Dummy("in-use"), before = Print(p);
    using (File.Open(Path.Combine(p, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        await Throws("open in another program", () => new Storage(store).Store(p, 0, 0, DateTime.Now, null, default));
    Equal(before, Print(p));
    True(!Directory.GetFileSystemEntries(store, "in-use*").Any(), "no traces on the SSD");
});

await Test("file changed while copying stops the move", async () =>
{
    string p = Dummy("changing", big: 60);
    bool changed = false;
    var spy = new Direct<TransferProgress>(x => { if (!changed && x.DoneFiles > 0) { changed = true; File.WriteAllText(Path.Combine(p, "new-file.txt"), "typed during the move"); } });
    await Throws("changed during the move", () => new Storage(store).Store(p, 0, 0, DateTime.Now, spy, default));
    True(File.Exists(Path.Combine(p, "new-file.txt")) && File.Exists(Path.Combine(p, "big.bin")), "original complete");
    True(!Directory.GetFileSystemEntries(store, "changing*").Any(), "no traces on the SSD");
});

await Test("cancel leaves the original complete", async () =>
{
    string p = Dummy("cancelled", big: 200), before = Print(p);
    using var cts = new CancellationTokenSource();
    var spy = new Direct<TransferProgress>(x => { if (x.Fraction > 0.1) cts.Cancel(); });
    try { await new Storage(store).Store(p, 0, 0, DateTime.Now, spy, cts.Token); throw new Exception("was not cancelled"); } catch (OperationCanceledException) { }
    Equal(before, Print(p));
    True(!Directory.GetFileSystemEntries(store, "cancelled*").Any(), "no traces on the SSD");
});

await Test("projects containing links are refused", async () =>
{
    string p = Dummy("linked"), outside = Dummy("outside"), before = Print(outside);
    (await Exec.Run("cmd", p, ["/c", "mklink", "/J", Path.Combine(p, "link"), outside])).Ok.Equals(true);
    await Throws("contains a link", () => new Storage(store).Store(p, 0, 0, DateTime.Now, null, default));
    Transfer.DeleteTree(p);
    Equal(before, Print(outside)); // deleting never follows a link
});

await Test("start-up repairs an interrupted move", async () =>
{
    var s = new Storage(store, [box]);
    // Stopped after the original was set aside, before the copy was finished: put it back.
    string a = Dummy("crash-early"), before = Print(a);
    Directory.Move(a, a + Transfer.Removing);
    Directory.CreateDirectory(Path.Combine(store, "crash-early" + Transfer.Partial));
    Equal(0, s.Recover().Count);
    Equal(before, Print(a));
    True(!Directory.Exists(Path.Combine(store, "crash-early" + Transfer.Partial)), "partial copy removed");
    // Stopped halfway through deleting the original: finish it.
    string b = Dummy("crash-late");
    await s.Store(b, 0, 0, DateTime.Now, null, default);
    Copy(s.Stored().Single(x => x.Info.OriginalPath == b).Folder, b + Transfer.Removing);
    File.Delete(Path.Combine(b + Transfer.Removing, "a.txt"));
    Equal(0, s.Recover().Count);
    True(!Directory.Exists(b + Transfer.Removing) && s.Stored().Any(x => x.Info.OriginalPath == b), "finished");
    // The set-aside folder holds something the copy lacks: never delete it.
    string c = Dummy("crash-odd");
    await s.Store(c, 0, 0, DateTime.Now, null, default);
    Copy(s.Stored().Single(x => x.Info.OriginalPath == c).Folder, c + Transfer.Removing);
    File.WriteAllText(Path.Combine(c + Transfer.Removing, "only-here.txt"), "precious");
    Equal(1, s.Recover().Count);
    True(File.Exists(Path.Combine(c + Transfer.Removing, "only-here.txt")), "kept");
    Transfer.DeleteTree(c + Transfer.Removing); // later repairs would rightly report it again
});

// "<parent of the storage folder>\<same path as on the PC>" is where hand-made copies are expected.
string pcPlace = Path.Combine(box, "My Projects"), byHand = Path.Combine(Path.GetDirectoryName(store)!, Path.GetRelativePath(Path.GetPathRoot(pcPlace)!, pcPlace));
Storage Both() => new(store, [pcPlace]);

await Test("folders pair up across real drive letters", () =>
{
    var s = new Storage(@"D:\Shelf", [@"C:\My Projects", @"D:\My Projects", @"D:\Work\Site", @"D:\Shelf"]);
    Equal(@"D:\My Projects=C:\My Projects|D:\Work\Site=C:\Work\Site", string.Join('|', s.Mirrors.Select(m => m.Ssd + "=" + m.Pc)));
    True(s.Holds(@"D:\My Projects") && !s.Holds(@"C:\My Projects"), "knows its own drive");
    return Task.CompletedTask;
});

await Test("projects put on the SSD by hand are known and can come back", async () =>
{
    string p = Dummy("My Projects\\by-hand"), there = Path.Combine(byHand, "by-hand");
    foreach (var f in Directory.GetFiles(p, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(f, new DateTime(2021, 2, 3, 4, 5, 6, DateTimeKind.Utc)); // an even second, see above
    string before = Print(p);
    Copy(p, there); CopyDates(p, there); Transfer.DeleteTree(p);
    var found = Both().Stored().Single(x => x.Folder == there);
    Equal(p, found.Info.OriginalPath);
    True(new Storage(store, [byHand]).Mirrors.Single().Ssd == byHand, "a folder on the SSD can be added itself");
    Equal(null, await Both().BringBack(found, null, default));
    Equal(before, Print(p));
    True(!Directory.Exists(there), "left the SSD");
});

await Test("freeing up a project that is already on the SSD adds what is missing there", async () =>
{
    string p = Dummy("My Projects\\twin", big: 5), there = Path.Combine(byHand, "twin");
    Copy(p, there); CopyDates(p, there);
    File.WriteAllText(Path.Combine(there, "only-on-ssd.txt"), "keep");
    Directory.CreateDirectory(Path.Combine(p, "new")); File.WriteAllText(Path.Combine(p, "new", "added.txt"), "new"); File.SetAttributes(Path.Combine(p, "new", "added.txt"), FileAttributes.ReadOnly);
    var seen = new List<double>();
    Equal(null, await Both().Merge(p, there, new Direct<TransferProgress>(x => { lock (seen) seen.Add(x.Fraction); }), default));
    True(!Path.Exists(p) && !Path.Exists(p + Transfer.Removing), "gone from the PC");
    Equal("new|keep|hello", string.Join('|', new[] { "new\\added.txt", "only-on-ssd.txt", "a.txt" }.Select(f => File.ReadAllText(Path.Combine(there, f)))));
    True(Math.Abs(seen.Last() - 1) < 1e-9, "progress ends at 1");
    True(!Directory.GetFiles(there, "*" + Transfer.Partial, SearchOption.AllDirectories).Any(), "no half files");
});

await Test("a different version on the SSD is never replaced, and nothing is removed", async () =>
{
    foreach (var (name, text) in new[] { ("differs-size", "hello, but longer"), ("differs-content", "jello") })
    {
        string p = Dummy("My Projects\\" + name), there = Path.Combine(byHand, name);
        Copy(p, there); CopyDates(p, there);
        File.WriteAllText(Path.Combine(p, "a.txt"), text); File.SetLastWriteTimeUtc(Path.Combine(p, "a.txt"), new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc)); // same date on purpose
        string pc = Print(p), ssd = Print(there);
        await Throws("different from the SSD", () => Both().Merge(p, there, null, default));
        Equal(pc, Print(p)); Equal(ssd, Print(there));
        // Both versions can be kept instead.
        Equal(null, await Both().Store(p, 0, 0, DateTime.Now, null, default));
        Equal(2, Both().Stored().Count(x => x.Info.OriginalPath == p));
        Equal(ssd, Print(there));
    }
});

await Test("cancelling or using a project while freeing it leaves it complete", async () =>
{
    string p = Dummy("My Projects\\stop-merge", big: 200), there = Path.Combine(byHand, "stop-merge"), before = Print(p);
    Directory.CreateDirectory(there);
    using var cts = new CancellationTokenSource();
    try { await Both().Merge(p, there, new Direct<TransferProgress>(x => { if (x.Fraction > 0.1) cts.Cancel(); }), cts.Token); throw new Exception("was not cancelled"); } catch (OperationCanceledException) { }
    Equal(before, Print(p));
    True(!File.Exists(Path.Combine(there, "big.bin")) && !File.Exists(Path.Combine(there, "big.bin" + Transfer.Partial)), "no half file");
    using (File.Open(Path.Combine(p, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        await Throws("open in another program", () => Both().Merge(p, there, null, default));
    Equal(before, Print(p));
});

await Test("start-up repairs an interrupted move of a hand-made copy", async () =>
{
    // Stopped halfway through removing the PC's copy.
    string a = Dummy("My Projects\\half-freed"), there = Path.Combine(byHand, "half-freed");
    Copy(a, there); CopyDates(a, there); Directory.Move(a, a + Transfer.Removing); File.Delete(Path.Combine(a + Transfer.Removing, "a.txt"));
    // Stopped halfway through removing the SSD's copy after bringing it back.
    string b = Dummy("My Projects\\half-back"), bThere = Path.Combine(byHand, "half-back");
    Copy(b, bThere + Transfer.Removing); CopyDates(b, bThere + Transfer.Removing);
    // Set aside on the SSD, but not on the PC yet: goes back.
    Directory.CreateDirectory(Path.Combine(byHand, "early" + Transfer.Removing)); File.WriteAllText(Path.Combine(byHand, "early" + Transfer.Removing, "x.txt"), "x");
    Equal(0, Both().Recover().Count);
    True(!Directory.Exists(a + Transfer.Removing) && File.Exists(Path.Combine(there, "a.txt")), "PC side finished");
    True(!Directory.Exists(bThere + Transfer.Removing) && File.Exists(Path.Combine(b, "a.txt")), "SSD side finished");
    True(File.Exists(Path.Combine(byHand, "early", "x.txt")), "put back");
    await Task.CompletedTask;
});

await Test("any folder can go and come back, also without a note", async () =>
{
    var s = new Storage(store);
    string p = Dummy("deep\\er\\anything"), before = Print(p);
    Equal(null, await s.Store(p, 0, 0, DateTime.Now, null, default));
    string there = s.Stored().Single(x => x.Info.OriginalPath == p).Folder;
    Equal(p, s.HomeOf(there));
    Equal(null, s.HomeOf(Path.Combine(there, "sub"))); // part of a stored folder
    Equal(null, s.HomeOf(store));
    Equal(null, await s.BringBack(s.Stored().Single(x => x.Folder == there), null, default));
    True(before.Split('\n').Length == Print(p).Split('\n').Length, "all files are back");
    True(!Directory.GetFileSystemEntries(store, "anything*").Any() && !Directory.GetFiles(store, "*.moving.json").Any(), "nothing left on the SSD");
    // One that was never moved by Shelf goes to the same path on the PC.
    var real = new Storage(@"D:\Shelf");
    Equal(@"C:\My Projects\Web\Shop", real.HomeOf(@"D:\My Projects\Web\Shop"));
    foreach (var no in new[] { @"D:\", @"D:\Shelf", @"D:\$RECYCLE.BIN", @"D:\System Volume Information", @"D:\Windows\x", @"D:\Users", @"C:\Models" }) Equal(null, real.HomeOf(no));
});

await Test("folders Windows and programs need can't be moved", () =>
{
    string me = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    foreach (var no in new[] { @"C:\", @"C:\Windows", @"C:\Windows\Temp", @"C:\Program Files", @"C:\Program Files (x86)\Steam", @"C:\ProgramData\x", @"C:\Users", me, me + @"\Documents", me + @"\Downloads", me + @"\AppData", me + @"\AppData\Local", me + @"\AppData\Local\Packages\x", @"C:\$Recycle.Bin\x",
        AppContext.BaseDirectory.TrimEnd('\\'), Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd('\\'))! }) True(Storage.MustStay(no), no);
    foreach (var yes in new[] { me + @"\Documents\Notes", me + @"\.notes", me + @"\AppData\Local\Notes", @"C:\Models", @"C:\My Projects\Web", @"C:\WindowsOld2", @"C:\Program Files Mine" }) True(!Storage.MustStay(yes), yes);
    return Task.CompletedTask;
});

await Test("start-up repairs interrupted moves of folders from anywhere", async () =>
{
    var s = new Storage(store); // knows no places at all
    string Moving(string from, string to) { string f = Path.Combine(store, Guid.NewGuid().ToString("N") + ".moving.json"); File.WriteAllText(f, System.Text.Json.JsonSerializer.Serialize(new { From = from, To = to })); return f; }
    // To the SSD: set aside before the copy was finished.
    string a = Dummy("far\\a"), before = Print(a);
    File.WriteAllText(Path.Combine(store, "a.shelf.json"), System.Text.Json.JsonSerializer.Serialize(new StoredInfo(a, 0, 0, DateTime.Now, DateTime.Now)));
    Directory.Move(a, a + Transfer.Removing); Directory.CreateDirectory(Path.Combine(store, "a" + Transfer.Partial));
    // Back to the PC: copied, half removed from the SSD.
    string b = Dummy("far\\b"), loose = Path.Combine(box, "drive", "Loose", "b");
    Copy(b, loose + Transfer.Removing); CopyDates(b, loose + Transfer.Removing); File.Delete(Path.Combine(loose + Transfer.Removing, "a.txt")); Moving(loose, b);
    // Back to the PC: stopped while copying.
    string c = Path.Combine(box, "drive", "Loose", "c"), cHome = Path.Combine(box, "far", "c");
    Directory.CreateDirectory(c); Directory.CreateDirectory(cHome + Transfer.Partial); Moving(c, cHome);
    Equal(0, s.Recover().Count);
    Equal(before, Print(a));
    True(!Directory.Exists(loose + Transfer.Removing) && File.Exists(Path.Combine(b, "a.txt")), "finished removing");
    True(Directory.Exists(c) && !Directory.Exists(cHome + Transfer.Partial), "half copy removed, original kept");
    Equal(0, Directory.GetFiles(store, "*.moving.json").Length);
    File.Delete(Path.Combine(store, "a.shelf.json"));
    await Task.CompletedTask;
});

await Test("moved folders move in the drive view too", () =>
{
    string[] head = ["File Name,Size,Allocated,Modified,Attributes,Files,Folders"];
    string Line(string path, int mb, int files) => $"\"{path}\",{mb << 20},{mb << 20},2026/12/20 16:08:18,0,{files},0";
    var pc = Snapshot.Build([.. head, Line(@"C:\", 30, 6), Line(@"C:\a\", 20, 3), Line(@"C:\a\notes\", 15, 2), Line(@"C:\a\notes\m.bin", 14, 0), Line(@"C:\b\", 10, 3)]);
    var ssd = Snapshot.Build([.. head, Line(@"D:\", 5, 1), Line(@"D:\x\", 5, 1)]);
    ssd.Put(@"D:\Shelf\notes (2)", pc.Take(@"C:\a\notes")!);
    Equal((15L << 20, 4, "b"), (pc.Root.Size, pc.Root.Files, pc.Root.Children[0].Name)); // still largest first
    Equal((20L << 20, 3, "Shelf"), (ssd.Root.Size, ssd.Root.Files, ssd.Root.Children[0].Name));
    Equal(@"D:\Shelf\notes (2)\m.bin", ssd.Root.BigFiles().Single().Path);
    Equal(null, pc.Take(@"C:\a\notes"));
    pc.Put(@"C:\a\notes", ssd.Take(@"D:\Shelf\notes (2)")!);
    Equal((30L << 20, 6, "a"), (pc.Root.Size, pc.Root.Files, pc.Root.Children[0].Name));
    return Task.CompletedTask;
});

await Test("space view adds up and survives saving", async () =>
{
    string root = Path.Combine(box, "space é"), sub = Path.Combine(root, "sub, one");
    Directory.CreateDirectory(sub);
    File.WriteAllBytes(Path.Combine(sub, "big.MP4"), new byte[3 << 20]); File.WriteAllBytes(Path.Combine(root, "mid.bin"), new byte[2 << 20]);
    File.WriteAllBytes(Path.Combine(sub, "small.mp4"), new byte[5000]); File.WriteAllText(Path.Combine(root, "README"), new string('x', 5000));
    var snap = await Scanner.Everything(root, default);
    string file = Path.Combine(box, "cache", "space.bin");
    snap.Save(file);
    foreach (var s in new[] { snap, Snapshot.Load(file)! })
    {
        Equal("sub, one|mid.bin", string.Join('|', s.Root.Children.Select(c => c.Name)));
        Equal(4, s.Root.Files);
        Equal(Path.Combine(sub, "big.MP4"), s.Root.BigFiles().First().Path);
        var video = s.Types.Single(t => t.Type.Equals(".mp4", StringComparison.OrdinalIgnoreCase));
        Equal(2, video.Files);
        Equal(s.Root.Size, s.Types.Sum(t => t.Size));
        Equal(sub, s.Find(sub).Path); Equal(root, Path.TrimEndingDirectorySeparator(s.Find(Path.Combine(root, "deleted")).Path));
    }
    File.WriteAllBytes(file, File.ReadAllBytes(file)[..40]);
    Equal(null, Snapshot.Load(file)); // damaged: measure again
    using var cts = new CancellationTokenSource(50);
    try { await Scanner.Everything(@"C:\Windows", cts.Token); throw new Exception("was not stopped"); } catch (OperationCanceledException) { }
});

await Test("WizTree sizes match the real ones", async () =>
{
    string root = Path.Combine(box, "scan é"), p = Path.Combine(root, "proj, with comma");
    Directory.CreateDirectory(Path.Combine(p, "sub"));
    File.WriteAllBytes(Path.Combine(p, "sub", "x.bin"), new byte[123_456]);
    File.WriteAllBytes(Path.Combine(p, "y.bin"), new byte[1000]);
    var found = (await Scanner.Scan(root, default))[p];
    Equal((124_456L, 2), (found.Size, found.Files));
    True((DateTime.Now - found.Modified).Duration() < TimeSpan.FromHours(1), "date " + found.Modified);
});

group = "git";
await Test("secret names", () =>
{
    foreach (var s in new[] { ".env", "a/.env.local", "id_rsa", "x/server.pem", "client_secret_123.json", "token.json", "credentials.json" }) True(GitHub.LooksSecret(s), s);
    foreach (var s in new[] { ".env.example", "tokenizer.json", "environment.ts", "keyboard.js", "secretary.txt" }) True(!GitHub.LooksSecret(s), s);
    return Task.CompletedTask;
});

// GitHub is played by a local repository that git is told to use for github.com addresses.
string fake = Path.Combine(box, "fakehub.git");
string config = Path.Combine(box, "gitconfig");
await Sh(box, "init", "-q", "--bare", fake);
File.WriteAllText(config, $"[user]\n name = Tester\n email = t@example.test\n[init]\n defaultBranch = main\n[filter \"lfs\"]\n clean = git-lfs clean -- %f\n smudge = git-lfs smudge -- %f\n process = git-lfs filter-process\n required = true\n[url \"file:///{fake.Replace('\\', '/')}\"]\n insteadOf = https://github.com/me/demo.git\n");
Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", config);
GitHub.GetAccess = _ => Task.FromResult(new RepoAccess(false, true));
GitHub.CreateRepo = _ => Task.FromResult("https://github.com/me/demo.git");
var nothing = new Dictionary<string, FolderInfo>();

await Test("backup of a project that never had git", async () =>
{
    string p = Dummy("plain");
    Directory.CreateDirectory(Path.Combine(p, "node_modules")); File.WriteAllText(Path.Combine(p, "node_modules", "lib.js"), "x");
    File.WriteAllText(Path.Combine(p, ".env"), "PASSWORD=1");
    using (var f = File.Create(Path.Combine(p, "huge.bin"))) f.SetLength(101 << 20);
    Equal(Coverage.None, (await GitHub.Check(p, nothing)).Level);
    var plan = await GitHub.Plan(p, nothing);
    True(!Directory.Exists(Path.Combine(p, ".git")), "planning changes nothing");
    Equal("huge.bin|.env", string.Join('|', plan.Oversize.Concat(plan.Secrets)));
    await GitHub.Backup(plan, null, default);
    string uploaded = await Sh(fake, "ls-tree", "-r", "--name-only", "backup/main");
    True(uploaded.Contains("a.txt") && !uploaded.Contains(".env") && !uploaded.Contains("huge") && !uploaded.Contains("node_modules"), uploaded);
    var state = await GitHub.Check(p, nothing);
    Equal((Coverage.Partial, "Backed up, except 101 MB"), (state.Level, state.Headline));
    File.WriteAllText(Path.Combine(p, "a.txt"), "edited");
    Equal("1 file not uploaded, 101 MB skipped", (await GitHub.Check(p, nothing)).Headline);
    await GitHub.Backup(await GitHub.Plan(p, nothing), null, default);
    Equal("edited", await Sh(fake, "show", "backup/main:a.txt"));
    Equal("2", await Sh(fake, "rev-list", "--count", "backup/main")); // the earlier backup is still there
});

await Test("backup never touches the user's own git work", async () =>
{
    await Sh(fake, "update-ref", "-d", "refs/heads/backup/main");
    string p = Dummy("worked-on");
    await Sh(p, "init", "-q"); await Sh(p, "add", "."); await Sh(p, "commit", "-qm", "first");
    await Sh(p, "remote", "add", "origin", "https://github.com/me/demo.git");
    await Sh(p, "branch", "side"); await Sh(p, "checkout", "-q", "side"); File.WriteAllText(Path.Combine(p, "side.txt"), "s"); await Sh(p, "add", "."); await Sh(p, "commit", "-qm", "side"); await Sh(p, "checkout", "-q", "main");
    File.WriteAllText(Path.Combine(p, "a.txt"), "staged"); await Sh(p, "add", "a.txt"); File.WriteAllText(Path.Combine(p, "a.txt"), "staged, then edited");
    File.WriteAllText(Path.Combine(p, "untracked.txt"), "u"); File.Delete(Path.Combine(p, "sub", "b.txt"));
    string status = await Sh(p, "status", "--porcelain"), staged = await Sh(p, "diff", "--cached"), branches = await Sh(p, "for-each-ref", "refs/heads");
    Equal("2 commits and 3 files not uploaded", (await GitHub.Check(p, nothing)).Headline);
    await GitHub.Backup(await GitHub.Plan(p, nothing), null, default);
    Equal(status, await Sh(p, "status", "--porcelain")); Equal(staged, await Sh(p, "diff", "--cached")); Equal(branches, await Sh(p, "for-each-ref", "refs/heads"));
    Equal("staged, then edited", await Sh(fake, "show", "backup/main:a.txt"));
    True(!(await Sh(fake, "ls-tree", "-r", "--name-only", "backup/main")).Contains("b.txt"), "deleted file is not in the newest backup");
    Equal("s", await Sh(fake, "show", "backup-branches/side:side.txt"));
    var state = await GitHub.Check(p, nothing);
    Equal((Coverage.Full, "Backed up"), (state.Level, state.Headline));
    True((await GitHub.Plan(p, nothing)).NothingToDo, "nothing to do");
    await Sh(fake, "update-ref", "-d", "refs/heads/backup/main"); // deleted on GitHub: must not still say "Backed up"
    True((await GitHub.Check(p, nothing)).Level == Coverage.Partial, "notices a backup deleted on GitHub");
});

await Test("oversized file in old history still allows a backup of today's files", async () =>
{
    string p = Dummy("heavy-history");
    await Sh(p, "init", "-q"); await Sh(p, "remote", "add", "origin", "https://github.com/me/demo.git");
    using (var f = File.Create(Path.Combine(p, "old.bin"))) f.SetLength(101 << 20);
    await Sh(p, "add", "."); await Sh(p, "commit", "-qm", "oops"); await Sh(p, "rm", "-q", "old.bin"); await Sh(p, "commit", "-qm", "removed");
    var plan = await GitHub.Plan(p, nothing);
    True(plan.HistoryBlocked, "noticed");
    await GitHub.Backup(plan, null, default);
    Equal("hello", await Sh(fake, "show", "backup/main:a.txt"));
    Equal(Coverage.Partial, (await GitHub.Check(p, nothing)).Level); // honest: the history is not there
});

await Test("a stopped backup doesn't block the next one", async () =>
{
    await Sh(fake, "update-ref", "-d", "refs/heads/backup/main");
    string p = Dummy("stopped", big: 90);
    using var cts = new CancellationTokenSource();
    var plan = await GitHub.Plan(p, nothing);
    var job = GitHub.Backup(plan, null, cts.Token);
    string gitLock = Path.Combine(p, ".git", "shelf-index.new.lock");
    for (int i = 0; i < 2000 && !File.Exists(gitLock); i++) await Task.Delay(5);
    cts.Cancel();
    try { await job; throw new Exception("was not stopped"); } catch (OperationCanceledException) { }
    True(File.Exists(gitLock), "the stop left git's lock behind, as in real life");
    await GitHub.Backup(await GitHub.Plan(p, nothing), null, default);
    Equal("hello", await Sh(fake, "show", "backup/main:a.txt"));
});

await Test("LFS files are uploaded, not just their pointers", async () =>
{
    await Sh(fake, "update-ref", "-d", "refs/heads/backup/main");
    string p = Dummy("lfs");
    await Sh(p, "init", "-q"); File.WriteAllText(Path.Combine(p, ".gitattributes"), "*.psd filter=lfs diff=lfs merge=lfs -text\n");
    var art = RandomNumberGenerator.GetBytes(300_000); File.WriteAllBytes(Path.Combine(p, "art.psd"), art);
    await GitHub.Backup(await GitHub.Plan(p, nothing), null, default);
    string hash = Convert.ToHexStringLower(SHA256.HashData(art));
    True((await Sh(fake, "show", "backup/main:art.psd")).Contains(hash), "pointer in the backup");
    True(File.Exists(Path.Combine(fake, "lfs", "objects", hash[..2], hash[2..4], hash)), "content on the server");
});

await Test("linked worktrees are found", async () =>
{
    string p = Dummy("main-tree");
    await Sh(p, "init", "-q"); await Sh(p, "add", "."); await Sh(p, "commit", "-qm", "first");
    string other = Path.Combine(box, "other-tree"); await Sh(p, "worktree", "add", "-q", other);
    Equal(other, (await GitHub.LinkedFolders(p)).Single());
});

Transfer.DeleteTree(box);
if (Directory.Exists(store)) Transfer.DeleteTree(store);
// Hand-made copies sit next to the storage folder, below the first folder of this run's own path.
for (string d = byHand; Directory.Exists(d) && d.Length > Path.GetDirectoryName(store)!.Length; d = Path.GetDirectoryName(d)!)
    if (d == byHand) Transfer.DeleteTree(d); else if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); else break;
Console.WriteLine(failed == 0 ? "\nALL PASSED" : $"\n{failed} FAILED");
return failed;

// ---- helpers ----

async Task Test(string name, Func<Task> body)
{
    if (only != "all" && only != group && !name.Contains(only)) return;
    if (!hasWizTree && (name is "space view adds up and survives saving" or "WizTree sizes match the real ones")) { Console.WriteLine($"skip  {name}  (WizTree isn't installed)"); return; }
    var clock = System.Diagnostics.Stopwatch.StartNew();
    try { await body(); Console.WriteLine($"ok    {name}  ({clock.ElapsedMilliseconds} ms)"); }
    catch (Exception e) { failed++; Console.WriteLine($"FAIL  {name}\n      {e.Message}\n{e.StackTrace}"); }
}
string Dummy(string name, int big = 1)
{
    string p = Path.Combine(box, name);
    Directory.CreateDirectory(Path.Combine(p, "sub")); Directory.CreateDirectory(Path.Combine(p, "empty"));
    File.WriteAllText(Path.Combine(p, "a.txt"), "hello"); File.WriteAllText(Path.Combine(p, "sub", "b.txt"), "b"); File.WriteAllBytes(Path.Combine(p, "zero.dat"), []);
    if (big > 1) File.WriteAllBytes(Path.Combine(p, "big.bin"), RandomNumberGenerator.GetBytes(big << 20));
    File.SetLastWriteTimeUtc(Path.Combine(p, "a.txt"), new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc));
    return p;
}
string Print(string root) => string.Join('\n', new DirectoryInfo(root).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
    .Select(e => $"{Path.GetRelativePath(root, e.FullName)} {(e is FileInfo f ? $"{f.LastWriteTimeUtc:s} {f.Attributes & (FileAttributes.Hidden | FileAttributes.ReadOnly)} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.FullName)))}" : "dir")}").Order());
void Copy(string from, string to)
{
    foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories).Prepend(from)) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
    foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)));
}
void CopyDates(string from, string to) { foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(Path.Combine(to, Path.GetRelativePath(from, f)), File.GetLastWriteTimeUtc(f)); }
async Task<string> Sh(string dir, params string[] a) => await Exec.Run("git", dir, a) is { Ok: true } r ? r.Text : throw new Exception($"git {string.Join(' ', a)} failed");
void Equal<T>(T want, T got) { if (!EqualityComparer<T>.Default.Equals(want, got)) throw new Exception($"wanted: {want}\n      got: {got}"); }
void True(bool ok, string what) { if (!ok) throw new Exception("not true: " + what); }
async Task Throws(string part, Func<Task> body)
{
    try { await body(); } catch (ShelfException e) when (e.Message.Contains(part)) { return; }
    throw new Exception($"expected a problem mentioning '{part}'");
}
class Direct<T>(Action<T> act) : IProgress<T> { public void Report(T value) => act(value); }
