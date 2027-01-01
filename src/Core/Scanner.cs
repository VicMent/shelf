using System.Diagnostics;

namespace Shelf;

public record FolderInfo(string Path, long Size, DateTime Modified, int Files);

/// <summary>Lets WizTree do the measuring and reads its export.</summary>
public static class Scanner
{
    static readonly string WizTree = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WizTree", "WizTree64.exe");

    /// <returns>Every folder under <paramref name="root"/>, by full path without trailing slash.</returns>
    public static Task<Dictionary<string, FolderInfo>> Scan(string root, CancellationToken ct) => Export(root, files: false, Parse, ct);

    /// <summary>Everything under <paramref name="root"/>, files too. A whole Windows drive takes about a minute.</summary>
    public static async Task<Snapshot> Everything(string root, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        return await Export(root, files: true, Snapshot.Build, ct) with { When = DateTime.Now, Seconds = clock.Elapsed.TotalSeconds };
    }

    static async Task<T> Export<T>(string root, bool files, Func<IEnumerable<string>, T> read, CancellationToken ct)
    {
        if (!File.Exists(WizTree)) throw new ShelfException($"WizTree isn't installed at {WizTree}.");
        string csv = Path.Combine(Path.GetTempPath(), $"shelf-{Guid.NewGuid():N}.csv");
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(files ? 15 : 3));
            using var p = Process.Start(new ProcessStartInfo(WizTree, $"\"{root}\" /export=\"{csv}\" /admin=0 /exportfiles={(files ? 1 : 0)} /exportfolders=1") { UseShellExecute = false })!;
            // Runs inside Cancel() itself, so closing Shelf never leaves WizTree or its large export behind.
            using var stop = limit.Token.Register(() => { p.Kill(); p.WaitForExit(); File.Delete(csv); });
            try { await p.WaitForExitAsync(limit.Token); limit.Token.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); throw new ShelfException($"WizTree took too long to scan {root}."); }
            if (!File.Exists(csv)) throw new ShelfException($"WizTree couldn't scan {root}.");
            return read(File.ReadLines(csv));
        }
        finally { File.Delete(csv); }
    }

    public static Dictionary<string, FolderInfo> Parse(IEnumerable<string> lines)
    {
        var result = new Dictionary<string, FolderInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in Rows(lines))
        {
            string path = Path.TrimEndingDirectorySeparator(r.Path);
            result[path] = new(path, r.Size, r.Modified, r.Files);
        }
        return result;
    }

    /// <summary>One line of the export. Folder paths end with a slash.</summary>
    public readonly record struct Row(string Path, long Size, long Allocated, DateTime Modified, int Files);

    public static IEnumerable<Row> Rows(IEnumerable<string> lines)
    {
        int size = -1, allocated = -1, modified = -1, files = -1;
        foreach (var line in lines)
        {
            if (size < 0)
            {
                var header = line.Split(',');
                if (header[0] != "File Name") continue; // the free version adds a line above the header
                (size, allocated, modified, files) = (Array.IndexOf(header, "Size") - 1, Array.IndexOf(header, "Allocated") - 1, Array.IndexOf(header, "Modified") - 1, Array.IndexOf(header, "Files") - 1);
                if (size < 0 || allocated < 0 || modified < 0 || files < 0) throw new ShelfException("WizTree's export looks different from what Shelf expects.");
                continue;
            }
            int end = line.LastIndexOf('"');
            if (end < 1) continue;
            yield return Read(line, end);
        }
        if (size < 0) throw new ShelfException("WizTree's export looks different from what Shelf expects.");

        // A Windows drive has millions of lines, so this avoids making a string for every value.
        Row Read(string line, int end)
        {
            var values = line.AsSpan(end + 2);
            Span<Range> cells = stackalloc Range[16];
            values.Split(cells, ',');
            return new(line[1..end], long.Parse(values[cells[size]]), long.Parse(values[cells[allocated]]), Date(values[cells[modified]]), int.Parse(values[cells[files]]));
        }
        // Always yyyy/MM/dd HH:mm:ss; anything else, such as a file without a date, counts as unknown.
        static DateTime Date(ReadOnlySpan<char> t) => t.Length == 19 && int.TryParse(t[..4], out int year) && year > 0
            ? new(year, int.Parse(t[5..7]), int.Parse(t[8..10]), int.Parse(t[11..13]), int.Parse(t[14..16]), int.Parse(t[17..])) : default;
    }
}
