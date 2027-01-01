using System.Text.Json;
using System.Text.RegularExpressions;

namespace Shelf;

public enum Coverage { None, Partial, Full, Unknown }
public record GitHubState(Coverage Level, string Headline, List<string> Gaps, string? Url);
public record BackupProgress(string Status, double Fraction);
public record RepoAccess(bool IsPublic, bool CanUpload);

public record BackupPlan(string Path, string? Repo, bool IsPublic, List<string> Wanted, int Files, long Bytes, int Commits,
    List<string> Oversize, List<string> Secrets, List<string> SecretsInHistory, List<string> Nested, long IgnoredBytes, bool HistoryBlocked)
{
    /// <summary>GitHub refuses uploads over 2 GB.</summary>
    public bool TooLarge => Bytes > 2L << 30;
    public bool NothingToDo => Files == 0 && Commits == 0;
}

/// <summary>
/// Backs up through a private index file and "backup/..." branches, so the user's branches, staging area and history stay as they are.
/// </summary>
public static partial class GitHub
{
    static readonly string Gh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI", "gh.exe");
    const long MaxFile = 100L << 20, MaxLfsFile = 2L << 30;

    static readonly HashSet<string> RebuildableNames = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", ".venv", "venv", "__pycache__", ".next", ".gradle", ".expo", ".godot", "obj", ".pytest_cache", ".mypy_cache", ".vs" };

    [GeneratedRegex(@"(^|/)(\.env(\.(?!example|sample|template|dist)[^/]*)?|id_(rsa|dsa|ecdsa|ed25519)|[^/]*\.(pem|key|pfx|p12|jks|keystore|ppk)|(client_secret|credentials|service[-_]?account|secrets?|tokens?)([-_.][^/]*)?\.(json|ya?ml|toml|txt|pickle)|cookies\.txt|\.npmrc|\.pypirc|\.netrc)$", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();
    [GeneratedRegex(@"github\.com[:/]+([^/]+/[^/]+?)(\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex RepoName();
    [GeneratedRegex(@"(Compressing|Writing) objects:\s+(\d+)%")]
    private static partial Regex PushPercent();
    [GeneratedRegex(@"\b[A-Z0-9]{4}-[A-Z0-9]{4}\b")]
    private static partial Regex OneTimeCode();

    public static bool LooksSecret(string path) => SecretName().IsMatch(path);

    // ---- Account --------------------------------------------------------------------------------

    public static string? Account { get; private set; }

    public static async Task<string?> FindAccount()
    {
#if DEBUG
        // Lets the window be tried out with dummy projects and no GitHub account.
        if (Environment.GetEnvironmentVariable("SHELF_FAKE_REPO") is { Length: > 0 } fake)
        {
            GetAccess = _ => Task.FromResult(new RepoAccess(false, true));
            CreateRepo = _ => Task.FromResult(fake);
            return Account = "demo";
        }
#endif
        if (!File.Exists(Gh)) return Account = null;
        var user = await Exec.Run(Gh, Path.GetTempPath(), ["api", "user", "--jq", ".login"]);
        if (user.Ok) return Account = user.Text;
        // Offline but signed in still counts as signed in.
        return Account = (await Exec.Run(Gh, Path.GetTempPath(), ["auth", "token"])).Ok ? "GitHub" : null;
    }

    /// <summary>Signs in through the browser. Shelf only ever sees the one-time code, never a password.</summary>
    public static async Task SignIn(Action<string> onCode, CancellationToken ct)
    {
        if (!File.Exists(Gh)) throw new ShelfException("GitHub's gh tool isn't installed.");
        string seen = "";
        bool shown = false;
        var result = await Exec.Run(Gh, Path.GetTempPath(),
            ["auth", "login", "--hostname", "github.com", "--git-protocol", "https", "--web", "--skip-ssh-key"],
            env: new Dictionary<string, string> { ["GH_BROWSER"] = "cmd /c rem" }, // Shelf opens the page itself, after showing the code
            onError: text =>
            {
                seen += text;
                if (!shown && OneTimeCode().Match(seen) is { Success: true } m) { shown = true; onCode(m.Value); }
            }, ct: ct);
        if (!result.Ok || await FindAccount() == null) throw new ShelfException("GitHub sign-in didn't finish. " + LastLine(result.Err));
    }

    // Replaced by the tests, which have no GitHub.
    public static Func<string, Task<RepoAccess>> GetAccess = async repo =>
    {
        var r = await Exec.Run(Gh, Path.GetTempPath(), ["repo", "view", repo, "--json", "visibility,viewerPermission"]);
        if (!r.Ok) throw new ShelfException($"Couldn't open {repo} on GitHub. {LastLine(r.Err)}");
        var json = JsonDocument.Parse(r.Out).RootElement;
        return new(json.GetProperty("visibility").GetString() != "PRIVATE", json.GetProperty("viewerPermission").GetString() is "ADMIN" or "MAINTAIN" or "WRITE");
    };

    public static Func<string, Task<string>> CreateRepo = async name =>
    {
        for (int i = 1; ; i++)
        {
            string attempt = i == 1 ? name : $"{name}-{i}";
            var r = await Exec.Run(Gh, Path.GetTempPath(), ["repo", "create", attempt, "--private", "--description", "Backed up from this PC by Shelf"]);
            if (r.Ok) return r.Lines.Last(l => l.Contains("github.com")) + ".git";
            if (i == 9 || !r.Err.Contains("already exists")) throw new ShelfException("Couldn't create the GitHub project. " + LastLine(r.Err));
        }
    };

    // ---- Status ---------------------------------------------------------------------------------

    public static async Task<GitHubState> Check(string path, IReadOnlyDictionary<string, FolderInfo> folders, CancellationToken ct = default)
    {
        var none = new GitHubState(Coverage.None, "Not on GitHub", [], null);
        if (!IsRepo(path)) return none;
        var (remote, repo) = await FindRemote(path);
        if (repo == null) return none;
        string url = "https://github.com/" + repo;
        var heads = await RemoteHeads(path, remote, ct);
        if (heads == null) return new(Coverage.Unknown, Account == null ? "Sign in to check GitHub" : "Couldn't check GitHub", [], url);

        int commits = await Unpushed(path, heads);
        var changed = await Sort(path, await Changed(path, heads));
        var ignored = await Ignored(path, folders);

        var gaps = new List<string>();
        if (commits > 0) gaps.Add($"{Count(commits, "commit")} not uploaded");
        if (changed.Upload.Count > 0) gaps.Add($"{Count(changed.Upload.Count, "changed file")} not uploaded");
        bool waiting = gaps.Count > 0;
        long skippedBytes = ignored.Bytes + changed.Oversize.Sum(f => Size(path, f));
        int secrets = ignored.Secrets + changed.Secrets.Count;
        if (skippedBytes >= 1_000_000) gaps.Add($"{Bytes(skippedBytes)} of files git skips or GitHub refuses");
        if (secrets > 0) gaps.Add($"{Count(secrets, "file")} with passwords or keys, kept off GitHub");
        if (changed.Nested.Count > 0) gaps.Add($"{Count(changed.Nested.Count, "separate git project")} inside it");

        string headline = waiting
            ? string.Join(" and ", new[] { commits > 0 ? Count(commits, "commit") : null, changed.Upload.Count > 0 ? Count(changed.Upload.Count, "file") : null }.OfType<string>()) + " not uploaded" + (skippedBytes >= 100_000_000 ? $", {Bytes(skippedBytes)} skipped" : "")
            : gaps.Count == 0 ? "Backed up"
            : skippedBytes >= 1_000_000 ? $"Backed up, except {Bytes(skippedBytes)}"
            : secrets > 0 ? $"Backed up, except {Count(secrets, "secret file")}" : "Backed up, except projects inside it";
        return new(gaps.Count == 0 ? Coverage.Full : Coverage.Partial, headline, gaps, url);
    }

    static bool IsRepo(string path) => Path.Exists(Path.Combine(path, ".git"));

    static async Task<(string Remote, string? Repo)> FindRemote(string path)
    {
        // Read from config, because "git remote get-url" applies the user's URL rewrites.
        var r = await Git(path, ["config", "--get-regexp", @"^remote\..*\.url$"]);
        return r.Lines.Select(l => l.Split(' ', 2)).Where(l => l.Length == 2)
            .Select(l => (Remote: l[0]["remote.".Length..^".url".Length], Match: RepoName().Match(l[1]))).Where(x => x.Match.Success)
            .OrderByDescending(x => x.Remote == "origin").Select(x => (x.Remote, (string?)x.Match.Groups[1].Value)).FirstOrDefault(("", null));
    }

    /// <summary>What GitHub really has right now, or null when it can't be reached.</summary>
    static async Task<Dictionary<string, string>?> RemoteHeads(string path, string remote, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var r = await Git(path, ["ls-remote", "--heads", remote], ct: limit.Token);
            return r.Ok ? r.Lines.Select(l => l.Split('\t')).ToDictionary(l => l[1], l => l[0]) : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    static async Task<List<string>> NotOnRemote(string path, IEnumerable<string> tips, Dictionary<string, string> heads) =>
        ["--ignore-missing", .. tips, .. await HasHead(path) ? new[] { "HEAD" } : [], "--not", .. heads.Values.Distinct()];

    static async Task<bool> HasHead(string path) => (await Git(path, ["rev-parse", "-q", "--verify", "HEAD^{commit}"])).Ok;

    static async Task<int> Unpushed(string path, Dictionary<string, string> heads) =>
        int.TryParse((await Git(path, ["rev-list", "--count", .. await NotOnRemote(path, ["--branches"], heads)])).Text, out int n) ? n : 0;

    /// <summary>Files that differ from what is on GitHub's backup, or from the last commit when there is no backup yet.</summary>
    static async Task<List<string>> Changed(string path, Dictionary<string, string> heads)
    {
        string branch = await Branch(path), index = Path.Combine(await GitDir(path), "shelf-index");
        var local = await Git(path, ["rev-parse", "-q", "--verify", "refs/shelf/" + branch]);
        if (File.Exists(index) && local.Ok && heads.GetValueOrDefault("refs/heads/backup/" + branch) == local.Text)
        {
            var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
            await Git(path, ["update-index", "-q", "--refresh"], env: env);
            var edited = await Must(path, ["diff-files", "--name-only", "-z"], env: env);
            var added = await Must(path, ["ls-files", "-o", "--exclude-standard", "-z"], env: env);
            return [.. edited.Items, .. added.Items];
        }
        return (await Must(path, ["status", "--porcelain", "--no-renames", "-uall", "-z"])).Items.Select(l => l[3..]).ToList();
    }

    static async Task<(long Bytes, int Secrets)> Ignored(string path, IReadOnlyDictionary<string, FolderInfo> folders)
    {
        long bytes = 0;
        int secrets = 0;
        foreach (var item in (await Must(path, ["ls-files", "-o", "-i", "--exclude-standard", "--directory", "-z"])).Items)
        {
            string full = Path.Combine(path, item.TrimEnd('/').Replace('/', '\\'));
            if (IsRebuildable(full)) continue;
            if (item.EndsWith('/')) bytes += folders.TryGetValue(full, out var f) ? f.Size : 0;
            else { bytes += Size(path, item); if (LooksSecret(item)) secrets++; }
        }
        return (bytes, secrets);
    }

    /// <summary>Folders that tools recreate by themselves, so nothing is lost without them.</summary>
    static bool IsRebuildable(string full) => full.Split('\\').Any(RebuildableNames.Contains)
        || Path.GetFileName(full) is "Library" or "Temp" && Directory.Exists(Path.Combine(Path.GetDirectoryName(full)!, "ProjectSettings"));

    record Sorted(List<string> Upload, List<string> Oversize, List<string> Secrets, List<string> Nested);

    static async Task<Sorted> Sort(string path, IEnumerable<string> names, IDictionary<string, string>? env = null)
    {
        var s = new Sorted([], [], [], []);
        var big = new List<string>();
        foreach (var n in names)
            if (n.EndsWith('/') || Directory.Exists(Path.Combine(path, n))) s.Nested.Add(n);
            else if (LooksSecret(n)) s.Secrets.Add(n);
            else if (Size(path, n) > MaxFile) big.Add(n);
            else s.Upload.Add(n);
        if (big.Count > 0)
        {
            // Large files are fine when the project hands them to Git LFS.
            var attributes = (await Must(path, ["check-attr", "-z", "--stdin", "filter"], string.Join('\0', big) + "\0", env)).Items.Chunk(3);
            foreach (var a in attributes) (a[2] == "lfs" && Size(path, a[0]) <= MaxLfsFile ? s.Upload : s.Oversize).Add(a[0]);
        }
        return s;
    }

    // ---- Backup ---------------------------------------------------------------------------------

    /// <summary>Works out exactly what a backup would upload, without changing anything.</summary>
    public static async Task<BackupPlan> Plan(string path, IReadOnlyDictionary<string, FolderInfo> folders)
    {
        if (!IsRepo(path))
        {
            string temp = Path.Combine(Path.GetTempPath(), $"shelf-{Guid.NewGuid():N}");
            try
            {
                (await Exec.Run("git", Path.GetTempPath(), ["init", "-q", temp])).Check();
                WriteExcludes(path, Path.Combine(temp, ".git"));
                var env = new Dictionary<string, string> { ["GIT_DIR"] = Path.Combine(temp, ".git"), ["GIT_WORK_TREE"] = path };
                var all = await Sort(path, (await Must(path, ["ls-files", "-o", "--exclude-standard", "-z"], env: env)).Items, env);
                return new(path, null, false, all.Upload, all.Upload.Count, all.Upload.Sum(f => Size(path, f)), 0, all.Oversize, all.Secrets, [], all.Nested, 0, false);
            }
            finally { if (Directory.Exists(temp)) Transfer.DeleteTree(temp); }
        }

        var (remote, repo) = await FindRemote(path);
        var access = repo == null ? new(false, true) : await GetAccess(repo);
        if (!access.CanUpload) throw new ShelfException($"This project belongs to {repo} on GitHub, and your account can't upload there.");
        var heads = repo == null ? [] : await RemoteHeads(path, remote) ?? throw new ShelfException("Couldn't reach GitHub. Check your connection and try again.");

        var tracked = (await Must(path, ["ls-files", "-z"])).Items.Distinct().Where(f => File.Exists(Path.Combine(path, f))).ToList();
        var fresh = await Sort(path, (await Must(path, ["ls-files", "-o", "--exclude-standard", "-z"])).Items);
        var old = await Sort(path, tracked);
        List<string> wanted = [.. old.Upload, .. old.Secrets, .. fresh.Upload];
        var wantedSet = wanted.ToHashSet();
        // With a copy on GitHub only the differences travel; deleted files count as a change but weigh nothing.
        var travels = repo == null ? wanted : (await Changed(path, heads)).Where(f => wantedSet.Contains(f) || tracked.Contains(f) || !Path.Exists(Path.Combine(path, f))).ToList();

        // One oversized file anywhere in the history makes GitHub refuse all of it.
        var omitted = await Git(path, ["rev-list", "--objects", $"--filter=blob:limit={MaxFile}", "--filter-print-omitted", .. await NotOnRemote(path, ["--branches"], heads)]);
        return new(path, repo, access.IsPublic, wanted, travels.Count, travels.Sum(f => Size(path, f)), await Unpushed(path, heads),
            [.. old.Oversize, .. fresh.Oversize], fresh.Secrets, old.Secrets, [.. old.Nested, .. fresh.Nested],
            (await Ignored(path, folders)).Bytes, omitted.Lines.Any(l => l.StartsWith('~')));
    }

    /// <returns>The address of the project on GitHub.</returns>
    public static async Task<string> Backup(BackupPlan plan, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        string path = plan.Path;
        if (!IsRepo(path))
        {
            await Must(path, ["init", "-q", "-b", "main"]);
            WriteExcludes(path, Path.Combine(path, ".git"));
        }
        string gitDir = await GitDir(path), branch = await Branch(path), index = Path.Combine(gitDir, "shelf-index"), draft = index + ".new";

        var (remote, repo) = await FindRemote(path);
        if (repo == null)
        {
            string url = await CreateRepo(Regex.Replace(Path.GetFileName(path), @"[^A-Za-z0-9._-]+", "-").Trim('-'));
            remote = (await Must(path, ["remote"])).Lines.Contains("origin") ? "github" : "origin";
            await Must(path, ["remote", "add", remote, url]);
            repo = RepoName().Match(url).Groups[1].Value;
        }
        var heads = await RemoteHeads(path, remote, ct) ?? throw new ShelfException("Couldn't reach GitHub. Check your connection and try again.");
        ct.ThrowIfCancellationRequested();

        // The snapshot is built in our own index file; the user's staging area is only read.
        string start = File.Exists(index) ? index : Path.Combine(gitDir, "index");
        File.Delete(draft);
        File.Delete(draft + ".lock"); // left behind when an earlier backup was stopped
        if (File.Exists(start)) File.Copy(start, draft);
        var env = new Dictionary<string, string>
        {
            ["GIT_INDEX_FILE"] = draft,
            ["GIT_AUTHOR_NAME"] = "Shelf", ["GIT_AUTHOR_EMAIL"] = "shelf@localhost", ["GIT_COMMITTER_NAME"] = "Shelf", ["GIT_COMMITTER_EMAIL"] = "shelf@localhost",
        };
        var wanted = plan.Wanted.Where(f => File.Exists(Path.Combine(path, f))).ToHashSet();
        var unwanted = (await Must(path, ["ls-files", "-z"], env: env)).Items.Where(f => !wanted.Contains(f)).ToHashSet();
        if (unwanted.Count > 0) await Must(path, ["update-index", "--force-remove", "-z", "--stdin"], string.Join('\0', unwanted) + "\0", env, ct);
        if (wanted.Count > 0)
        {
            // In portions, because git says nothing until it's done.
            long total = Math.Max(1, wanted.Sum(f => Size(path, f))), read = 0, portion = 0;
            var names = new List<string>();
            foreach (var f in wanted)
            {
                names.Add(f);
                portion += Size(path, f);
                if (portion < 24 << 20 && names.Count < 5000) continue;
                await Add();
            }
            await Add();

            async Task Add()
            {
                if (names.Count == 0) return;
                await Must(path, ["update-index", "--add", "-z", "--stdin"], string.Join('\0', names) + "\0", env, ct);
                progress?.Report(new("Reading files", Math.Min(1, (double)(read += portion) / total)));
                portion = 0;
                names.Clear();
            }
        }
        string tree = (await Must(path, ["write-tree"], env: env)).Text;

        // Building on the previous backup keeps every earlier backup reachable on GitHub.
        string target = "refs/heads/backup/" + branch;
        string? previous = heads.GetValueOrDefault(target);
        if (previous != null && !(await Git(path, ["cat-file", "-e", previous + "^{commit}"])).Ok) await Must(path, ["fetch", "-q", "--no-tags", remote, target], ct: ct);
        var head = plan.HistoryBlocked ? null : await Git(path, ["rev-parse", "-q", "--verify", "HEAD^{commit}"]) is { Ok: true } h ? h.Text : null;
        if (head != null && previous != null && (await Git(path, ["merge-base", "--is-ancestor", head, previous])).Ok) head = null;
        string commit = previous ?? "";
        if (previous == null || head != null || (await Must(path, ["rev-parse", previous + "^{tree}"])).Text != tree)
            commit = (await Must(path, ["commit-tree", tree, .. new[] { previous, head }.OfType<string>().SelectMany(p => new[] { "-p", p }), "-m", $"Backup {DateTime.Now:yyyy-MM-dd HH:mm}"], env: env)).Text;

        var specs = new List<string> { $"{commit}:{target}" };
        if (!plan.HistoryBlocked)
            foreach (var b in (await Must(path, ["for-each-ref", "--format=%(refname:short)", "refs/heads"])).Lines.Where(b => b != branch))
                if ((await Git(path, ["rev-list", "-n1", "--ignore-missing", "refs/heads/" + b, "--not", .. heads.Values.Distinct()])).Text != "")
                    specs.Add($"+refs/heads/{b}:refs/heads/backup-branches/{b}");

        // Git only stores pointers to LFS files; without this the backup would look complete but miss their content.
        if ((await Must(path, ["ls-files", "-z", "--", ":(attr:filter=lfs)"], env: env)).Items.Length > 0)
        {
            // The same conversation git has with LFS during a normal push.
            var lines = new List<string>();
            foreach (var (from, to) in specs.Select(s => s.TrimStart('+').Split(':')).Select(s => (s[0], s[1])))
                lines.Add($"{from} {(await Must(path, ["rev-parse", from])).Text} {to} {heads.GetValueOrDefault(to, new string('0', 40))}");
            (await Git(path, ["lfs", "pre-push", remote, $"https://github.com/{repo}.git"], string.Join('\n', lines) + "\n", ct: ct)).Check("Uploading the large files failed.");
        }

        string tail = "";
        // Media doesn't get smaller, so don't spend minutes trying.
        var push = await Git(path, ["-c", "core.bigFileThreshold=5m", "-c", "pack.compression=1", "push", "--no-verify", "--progress", remote, .. specs], ct: ct, onError: text =>
        {
            tail = (tail + text)[^Math.Min(200, tail.Length + text.Length)..];
            if (PushPercent().Matches(tail).LastOrDefault() is { } m) 
                progress?.Report(new(m.Groups[1].Value == "Writing" ? "Uploading to GitHub" : "Packing", int.Parse(m.Groups[2].Value) / 100.0));
        });
        push.Check("GitHub refused the upload.");

        // Believe GitHub, not the exit code.
        if ((await RemoteHeads(path, remote, ct))?.GetValueOrDefault(target) != commit) throw new ShelfException("The upload finished but GitHub doesn't show it. Try again.");
        await Must(path, ["update-ref", "refs/shelf/" + branch, commit]);
        File.Move(draft, index, overwrite: true);
        return $"https://github.com/{repo}/tree/backup/{branch}";
    }

    /// <summary>Goes in git's private exclude list, so no file of the project changes.</summary>
    static void WriteExcludes(string path, string gitDir)
    {
        var lines = RebuildableNames.Select(n => n + "/").ToList();
        if (Directory.Exists(Path.Combine(path, "ProjectSettings"))) lines.AddRange(["/Library/", "/Temp/"]);
        Directory.CreateDirectory(Path.Combine(gitDir, "info"));
        File.AppendAllLines(Path.Combine(gitDir, "info", "exclude"), lines);
    }

    // ---- Worktrees ------------------------------------------------------------------------------

    /// <summary>Other folders on this PC that stop working in git while this project is away.</summary>
    public static async Task<List<string>> LinkedFolders(string path)
    {
        if (!IsRepo(path)) return [];
        string self = Path.TrimEndingDirectorySeparator(path);
        return (await Git(path, ["worktree", "list", "--porcelain"])).Lines.Where(l => l.StartsWith("worktree "))
            .Select(l => Path.GetFullPath(l["worktree ".Length..]))
            .Where(p => !p.Equals(self, StringComparison.OrdinalIgnoreCase) && !p.StartsWith(self + "\\", StringComparison.OrdinalIgnoreCase) && Directory.Exists(p)).ToList();
    }

    // ---- Helpers --------------------------------------------------------------------------------

    static async Task<string> GitDir(string path) => Path.GetFullPath((await Must(path, ["rev-parse", "--absolute-git-dir"])).Text);
    static async Task<string> Branch(string path) => await Git(path, ["symbolic-ref", "-q", "--short", "HEAD"]) is { Ok: true } b ? b.Text : "detached";

    static async Task<ExecResult> Must(string path, IEnumerable<string> args, string? input = null, IDictionary<string, string>? env = null, CancellationToken ct = default) =>
        (await Git(path, args, input, env, null, ct)).Check();

    static ExecResult Check(this ExecResult r, string what = "Git reported a problem.") => r.Ok ? r : throw new ShelfException($"{what} {LastLine(r.Err)}");

    static Task<ExecResult> Git(string path, IEnumerable<string> args, string? input = null, IDictionary<string, string>? env = null, Action<string>? onError = null, CancellationToken ct = default)
    {
        var all = new Dictionary<string, string>
        {
            ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "never", ["GIT_OPTIONAL_LOCKS"] = "0", ["GIT_SSH_COMMAND"] = "ssh -oBatchMode=yes", ["LC_ALL"] = "C",
        };
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) all[k] = v;
        // Per call, so the user's own git settings are never changed. Hooks are off: they belong to the user's own commits and pushes.
        List<string> options = ["-c", "core.longpaths=true", "-c", "core.safecrlf=false", "-c", "core.hooksPath=/dev/null"];
        if (Account != null)
            options.AddRange(["-c", "credential.https://github.com.helper=", "-c", $"credential.https://github.com.helper=!'{Gh.Replace('\\', '/')}' auth git-credential"]);
        return Exec.Run("git", path, [.. options, .. args], input, all, onError, ct);
    }

    static string LastLine(string text) => text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .LastOrDefault(l => l.StartsWith("remote: error") || l.StartsWith("fatal") || l.StartsWith("error"), text.Trim().Split('\n').Last()).Trim();

    static long Size(string path, string name) => new FileInfo(Path.Combine(path, name)) is { Exists: true } f ? f.Length : 0;
    public static string Count(int n, string noun) => $"{n:N0} {noun}{(n == 1 ? "" : "s")}";

    /// <summary>Counts like Explorer and WizTree do (1 GB = 1024 MB), so the numbers match theirs.</summary>
    public static string Bytes(long n) => (n / 1024.0) switch
    {
        >= 100 * 1048576.0 and var k => $"{k / 1048576:N0} GB",
        >= 1000 * 1024.0 and var k => $"{k / 1048576:0.0} GB",
        >= 1000 and var k => $"{k / 1024:0} MB",
        var k => $"{Math.Ceiling(k):0} KB",
    };
}
