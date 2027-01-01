using System.Text.Json;

namespace Shelf;

public record StoredInfo(string OriginalPath, long Size, int Files, DateTime StoredAt, DateTime Modified, GitHubState? GitHub = null);
public record StoredProject(string Folder, StoredInfo Info);

/// <summary>
/// The storage folder on the SSD. A small note next to each project remembers where it came from.
/// Projects put on the SSD by hand count too: what is in D:\Projects belongs in C:\Projects.
/// </summary>
public class Storage(string root, IEnumerable<string>? places = null)
{
    const string Note = ".shelf.json";
    public string Root => root;
    public bool Connected => Directory.Exists(Path.GetPathRoot(root));

    /// <summary>Folders on the SSD that have projects directly inside them, each with its counterpart on the PC.</summary>
    public IReadOnlyList<(string Ssd, string Pc)> Mirrors { get; } = (places ?? []).Select(p => IsOn(root, p)
            ? (Ssd: p, Pc: PcSide(root, p)) : (Ssd: SsdSide(root, p), Pc: p))
        .Where(m => !m.Ssd.Equals(root, StringComparison.OrdinalIgnoreCase)).DistinctBy(m => m.Ssd, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>True when <paramref name="folder"/> is on the drive that holds the storage folder.</summary>
    public bool Holds(string folder) => IsOn(root, folder);
    static bool IsOn(string root, string folder) => folder.StartsWith(Path.GetDirectoryName(root)!.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    // The same path on the other drive.
    static string PcSide(string root, string folder) => Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, Path.GetRelativePath(Path.GetDirectoryName(root)!, folder));
    static string SsdSide(string root, string folder) => Path.Combine(Path.GetDirectoryName(root)!, Path.GetRelativePath(Path.GetPathRoot(folder)!, folder));

    /// <summary>Where a folder on the SSD goes when it comes back: where it came from, else the same path on the PC. Null when it has to stay.</summary>
    public string? HomeOf(string folder)
    {
        if (Path.GetDirectoryName(folder)?.Equals(root, StringComparison.OrdinalIgnoreCase) == true && ReadNote(folder) is { } note) return note.OriginalPath;
        if (!Holds(folder) || Touches(folder, root) || MustStay(folder)) return null;
        string home = PcSide(root, folder);
        return MustStay(home) ? null : home;
    }

    /// <summary>The copy of a PC folder at the same path on the SSD, if there is one.</summary>
    public string? CopyOf(string folder) => SsdSide(root, folder) is var there && Directory.Exists(there) && !Touches(there, root) ? there : null;

    static bool Inside(string folder, string outer) => (folder + "\\").StartsWith(outer.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    static bool Touches(string a, string b) => Inside(a, b) || Inside(b, a);

    static string Known(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
    static readonly string Profile = Known(Environment.SpecialFolder.UserProfile), Local = Known(Environment.SpecialFolder.LocalApplicationData), Roaming = Known(Environment.SpecialFolder.ApplicationData);
    /// <summary>Windows and installed programs: neither these nor anything in them.</summary>
    static readonly string[] Closed = new[]
    {
        Known(Environment.SpecialFolder.Windows), Known(Environment.SpecialFolder.ProgramFiles), Known(Environment.SpecialFolder.ProgramFilesX86), Known(Environment.SpecialFolder.CommonApplicationData),
        Path.Combine(Local, "Microsoft"), Path.Combine(Local, "Packages"), Path.Combine(Roaming, "Microsoft"), Path.Combine(Roaming, "Shelf"), Path.Combine(Local, "Shelf"), AppContext.BaseDirectory,
    }.Where(f => f != "").ToArray();
    /// <summary>Folders Windows expects to find; what is in them can move.</summary>
    static readonly string[] Fixed = new[]
    {
        Known(Environment.SpecialFolder.Desktop), Known(Environment.SpecialFolder.MyDocuments), Known(Environment.SpecialFolder.MyPictures), Known(Environment.SpecialFolder.MyMusic), Known(Environment.SpecialFolder.MyVideos),
        Path.Combine(Profile, "Downloads"), Local, Roaming, Path.Combine(Profile, "AppData", "LocalLow"), Path.GetTempPath(), Known(Environment.SpecialFolder.CommonDocuments), Environment.GetEnvironmentVariable("OneDrive") ?? "",
    }.Where(f => f != "").ToArray();

    /// <summary>True for folders that would break Windows, installed programs or Shelf itself when they move.</summary>
    public static bool MustStay(string folder)
    {
        string? parent = Path.GetDirectoryName(folder);
        if (parent == null) return true; // a whole drive
        string name = Path.GetFileName(folder), top = folder[Path.GetPathRoot(folder)!.Length..].Split('\\')[0];
        return top.StartsWith('$') || top.ToLowerInvariant() is "system volume information" or "recovery" or "config.msi" or "documents and settings" or "perflogs"
            || name.EndsWith(Transfer.Partial) || name.EndsWith(Transfer.Removing)
            || Closed.Any(c => Touches(folder, c)) || Fixed.Any(f => Inside(f, folder));
    }

    /// <summary>The drive that already has a Shelf folder, else the non-Windows drive with the most room.</summary>
    public static Storage? Find(IEnumerable<string> places)
    {
        if (Environment.GetEnvironmentVariable("SHELF_STORAGE") is { Length: > 0 } test) return new(test, places);
        string system = Path.GetPathRoot(Environment.SystemDirectory)!;
        var drives = DriveInfo.GetDrives()
            .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady && !d.Name.Equals(system, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => Directory.Exists(Path.Combine(d.Name, "Shelf"))).ThenByDescending(d => d.AvailableFreeSpace);
        return drives.FirstOrDefault() is { } drive ? new(Path.Combine(drive.Name, "Shelf"), places) : null;
    }

    public List<StoredProject> Stored()
    {
        static IEnumerable<string> Projects(string place) => !Directory.Exists(place) ? [] : Directory.GetDirectories(place).Where(d => !d.EndsWith(Transfer.Partial) && !d.EndsWith(Transfer.Removing));
        return Projects(root).Select(d => (d, ReadNote(d))).Where(x => x.Item2 != null).Select(x => new StoredProject(x.d, x.Item2!))
            .Concat(Mirrors.SelectMany(m => Projects(m.Ssd).Where(d => !d.Equals(root, StringComparison.OrdinalIgnoreCase))
                .Select(d => new StoredProject(d, new(Path.Combine(m.Pc, Path.GetFileName(d)), 0, 0, default, Directory.GetLastWriteTime(d))))))
            .ToList();
    }

    static StoredInfo? ReadNote(string folder) => Read<StoredInfo>(folder + Note);

    public async Task<string?> Store(string project, long size, int files, DateTime modified, IProgress<TransferProgress>? progress, CancellationToken ct, GitHubState? gitHub = null)
    {
        Directory.CreateDirectory(root);
        string name = Path.GetFileName(project), folder = Path.Combine(root, name);
        for (int i = 2; Path.Exists(folder) || File.Exists(folder + Note); i++) folder = Path.Combine(root, $"{name} ({i})");
        // Written first: once the original is gone, the way back must already be known.
        File.WriteAllText(folder + Note, JsonSerializer.Serialize(new StoredInfo(project, size, files, DateTime.Now, modified, gitHub)));
        try { return await Transfer.Run(project, folder, progress, ct); }
        catch { File.Delete(folder + Note); throw; }
    }

    public async Task<string?> BringBack(StoredProject p, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(p.Info.OriginalPath)!);
        var leftover = await Remembered(p.Folder, p.Info.OriginalPath, () => Transfer.Run(p.Folder, p.Info.OriginalPath, progress, ct));
        if (leftover == null) File.Delete(p.Folder + Note);
        return leftover;
    }

    /// <inheritdoc cref="Transfer.Merge"/>
    public Task<string?> Merge(string source, string existing, IProgress<TransferProgress>? progress, CancellationToken ct) =>
        Remembered(source, existing, () => Transfer.Merge(source, existing, progress, ct));

    record Moving(string From, string To);
    const string Pending = ".moving.json";

    /// <summary>These moves can start and end anywhere, so where they are is written down until they are done; Recover looks there.</summary>
    async Task<string?> Remembered(string from, string to, Func<Task<string?>> move)
    {
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, Guid.NewGuid().ToString("N") + Pending);
        File.WriteAllText(file, JsonSerializer.Serialize(new Moving(from, to)));
        try { return await move(); }
        finally { Forget(file, new(from, to)); }
    }

    static void Forget(string file, Moving m)
    {
        if (Directory.Exists(m.From + Transfer.Removing) || Directory.Exists(m.To + Transfer.Partial)) return;
        try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the next start tries again
    }

    static T? Read<T>(string file) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(file)); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Cleans up after a crash or power cut. Deletes an original only when its finished copy is provably complete.</summary>
    /// <returns>Folders that need a human to look at them.</returns>
    public List<string> Recover()
    {
        var stuck = new List<string>();
        if (!Connected) return stuck;
        string[] Notes(string kind) => Directory.Exists(root) ? Directory.GetFiles(root, "*" + kind) : [];
        var pending = Notes(Pending).Select(f => (File: f, Move: Read<Moving>(f)!)).Where(x => x.Move != null).ToList();
        // A folder can come from anywhere, so every place a note mentions is checked too.
        var parents = (places ?? []).Append(root).Concat(Mirrors.Select(m => m.Ssd))
            .Concat(Notes(Note).Select(Read<StoredInfo>).OfType<StoredInfo>().Select(n => Path.GetDirectoryName(n.OriginalPath)!))
            .Concat(pending.SelectMany(x => new[] { Path.GetDirectoryName(x.Move.From)!, Path.GetDirectoryName(x.Move.To)! })).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var stored = Stored();
        foreach (var removing in parents.SelectMany(p => Directory.GetDirectories(p, "*" + Transfer.Removing)))
        {
            string original = removing[..^Transfer.Removing.Length];
            string parent = Path.GetDirectoryName(original)!;
            string? mirror = Mirrors.FirstOrDefault(m => m.Ssd.Equals(parent, StringComparison.OrdinalIgnoreCase)).Pc;
            bool onSsd = mirror != null || parent.Equals(root, StringComparison.OrdinalIgnoreCase);
            // The SSD can hold two versions of one project; either may be the finished copy.
            var copies = (onSsd
                ? [mirror == null ? ReadNote(original)?.OriginalPath : Path.Combine(mirror, Path.GetFileName(original))]
                : stored.Where(s => s.Info.OriginalPath.Equals(original, StringComparison.OrdinalIgnoreCase)).Select(s => (string?)s.Folder))
                .Concat(pending.Where(x => x.Move.From.Equals(original, StringComparison.OrdinalIgnoreCase)).Select(x => (string?)x.Move.To)).Where(Directory.Exists).ToList();
            try
            {
                if (copies.Count > 0)
                {
                    if (!copies.Any(copy => Transfer.IsCoveredBy(removing, copy!))) { stuck.Add(removing); continue; }
                    Transfer.DeleteTree(removing);
                    if (onSsd) File.Delete(original + Note);
                }
                else if (!Path.Exists(original)) Transfer.MoveBack(removing, original);
                else stuck.Add(removing);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ShelfException) { stuck.Add(removing); }
        }
        // A partial copy always still has its original.
        foreach (var partial in parents.SelectMany(p => Directory.GetDirectories(p, "*" + Transfer.Partial)))
            try { Transfer.DeleteTree(partial); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { stuck.Add(partial); }
        foreach (var x in pending) Forget(x.File, x.Move);
        return stuck;
    }
}
