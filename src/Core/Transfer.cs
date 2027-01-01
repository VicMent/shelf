using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Shelf;

public record TransferProgress(double Fraction, long TotalBytes, int DoneFiles, int TotalFiles, string Current);

/// <summary>An expected problem, with a message written for the user.</summary>
public class ShelfException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The copy that is already there holds another version of a file.</summary>
public class DifferentVersion(string message) : ShelfException(message);

/// <summary>Moves a folder between drives. The original is only deleted once every copied file was re-read and matched.</summary>
public static partial class Transfer
{
    public const string Partial = ".shelf-partial";
    public const string Removing = ".shelf-removing";

    static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    record Entry(string Rel, long Size, DateTime Written, DateTime Created, FileAttributes Attributes);

    /// <returns>null, or the path of leftovers that could not be deleted (the move itself succeeded).</returns>
    public static Task<string?> Run(string source, string dest, IProgress<TransferProgress>? progress, CancellationToken ct) =>
        Task.Run(() => RunCore(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)), dest, progress, ct), CancellationToken.None);

    /// <summary>
    /// For a project that is already at <paramref name="existing"/>: adds the files missing there, and removes the original only when
    /// every file in it is also in that copy, byte for byte. Files that exist only in the copy stay. Never overwrites anything.
    /// </summary>
    public static Task<string?> Merge(string source, string existing, IProgress<TransferProgress>? progress, CancellationToken ct) => Task.Run(() =>
    {
        string removing = source + Removing;
        if (!Directory.Exists(source)) throw new ShelfException($"{source} no longer exists.");
        if (!Directory.Exists(existing)) throw new ShelfException($"{existing} no longer exists.");
        if (Path.Exists(removing)) throw new ShelfException($"Leftovers of an earlier move are in the way: {removing}");

        var (files, dirs) = List(source);
        var there = files.Select(f => (f, new FileInfo(Path.Combine(existing, f.Rel)))).Where(x => x.Item2.Exists).ToList();
        if (there.Where(x => x.Item2.Length != x.f.Size).Select(x => x.f.Rel).ToList() is { Count: > 0 } other)
            throw new DifferentVersion($"{GitHub.Count(other.Count, "file")} on this PC {(other.Count == 1 ? "is" : "are")} different from the SSD, such as {other[0]}.");
        CheckSpace(existing, files.Except(there.Select(x => x.f)).ToList(), dirs.Count);
        LockAway(source, removing);
        MoveBack(removing, source);

        try
        {
            foreach (var d in dirs) Directory.CreateDirectory(Path.Combine(existing, d.Rel));
            CopyAll(source, existing, files, progress, ct, merge: true);
            ct.ThrowIfCancellationRequested();
            LockAway(source, removing);
            if (!Same(files, List(removing).Files))
                throw new ShelfException("Files in this project changed during the check. Nothing was removed; try again when it's not in use.");
        }
        catch (Exception e)
        {
            if (Directory.Exists(removing) && !Directory.Exists(source)) MoveBack(removing, source);
            throw Friendly(e);
        }

        try { DeleteTree(removing); return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return removing; }
    }, CancellationToken.None);

    static string? RunCore(string source, string dest, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        string partial = dest + Partial, removing = source + Removing;
        if (!Directory.Exists(source)) throw new ShelfException($"{source} no longer exists.");
        if (Path.Exists(dest)) throw new ShelfException($"There is already something at {dest}. Rename or move that first, then try again.");
        if (Path.Exists(removing)) throw new ShelfException($"Leftovers of an earlier move are in the way: {removing}");

        var (files, dirs) = List(source);
        CheckSpace(dest, files, dirs.Count);

        // Fail now rather than after copying 100 GB.
        LockAway(source, removing);
        MoveBack(removing, source);

        try
        {
            if (Directory.Exists(partial)) DeleteTree(partial);
            Directory.CreateDirectory(partial);
            foreach (var d in dirs) Directory.CreateDirectory(Path.Combine(partial, d.Rel));

            CopyAll(source, partial, files, progress, ct);

            for (int i = dirs.Count - 1; i >= 0; i--)
                Directory.SetLastWriteTimeUtc(Path.Combine(partial, dirs[i].Rel), dirs[i].Written);

            ct.ThrowIfCancellationRequested();
            LockAway(source, removing);
            if (!Same(files, List(removing).Files))
                throw new ShelfException("Files in this project changed during the move. Nothing was removed; try again when it's not in use.");
            Directory.Move(partial, dest);
        }
        catch (Exception e)
        {
            if (Directory.Exists(removing) && !Directory.Exists(source)) MoveBack(removing, source);
            try { if (Directory.Exists(partial)) DeleteTree(partial); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            throw Friendly(e);
        }

        try { DeleteTree(removing); return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return removing; }
    }

    static Exception Friendly(Exception e) => e switch
    {
        // One failing file makes the others stop too; the failure is what matters.
        AggregateException a => Friendly(a.Flatten().InnerExceptions.OrderBy(x => x is OperationCanceledException).First()),
        ShelfException or OperationCanceledException => e,
        _ => new ShelfException($"The move stopped and the original was left in place. {e.Message}", e),
    };

    static void CopyAll(string source, string target, List<Entry> files, IProgress<TransferProgress>? progress, CancellationToken ct, bool merge = false)
    {
        long total = files.Sum(f => f.Size), handled = 0, lastReport = 0;
        int doneFiles = 0;

        void Report(long bytes, string current, bool force = false)
        {
            long now = Environment.TickCount64, sum = Interlocked.Add(ref handled, bytes), last = Interlocked.Read(ref lastReport);
            if (!force && (now - last < 80 || Interlocked.CompareExchange(ref lastReport, now, last) != last)) return;
            // Every byte is handled twice: once copied, once verified.
            progress?.Report(new(total == 0 ? 1 : sum / (2.0 * total), total, Volatile.Read(ref doneFiles), files.Count, current));
        }

        Parallel.ForEach(Partitioner.Create(files, EnumerablePartitionerOptions.NoBuffering),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, (f, loop) =>
            {
                string from = Path.Combine(source, f.Rel), final = Path.Combine(target, f.Rel);
                void Tick(int n) { Stop(loop, ct); Report(n, f.Rel); }
                if (merge && File.Exists(final))
                {
                    if (!HashFromDisk(from, Tick).AsSpan().SequenceEqual(HashFromDisk(final, Tick))) throw new DifferentVersion($"{f.Rel} on this PC is different from the SSD.");
                    Interlocked.Increment(ref doneFiles);
                    return;
                }
                // In a folder the user already has, a half-written file must never carry a real name.
                string to = merge ? final + Partial : final;
                if (merge) File.Delete(to);
                byte[] expected, actual;
                try { expected = Copy(from, to, Tick); actual = HashFromDisk(to, Tick); }
                catch when (merge) { File.Delete(to); throw; }
                if (!expected.AsSpan().SequenceEqual(actual))
                    throw new ShelfException($"The copy of {f.Rel} doesn't match the original. The original was left in place.");
                // exFAT rounds times to 2 seconds, so a project that comes back can differ by that much.
                File.SetCreationTimeUtc(to, f.Created);
                File.SetLastWriteTimeUtc(to, f.Written);
                File.SetAttributes(to, f.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive));
                if (merge) File.Move(to, final);
                Interlocked.Increment(ref doneFiles);
            });
        Report(0, "", force: true);
    }

    static void Stop(ParallelLoopState loop, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (loop.IsExceptional) throw new OperationCanceledException();
    }

    static byte[] Copy(string from, string to, Action<int> tick)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var src = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.SequentialScan);
            using var dst = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0);
            for (int n; (n = src.Read(buffer, 0, 1 << 20)) > 0; tick(n))
            {
                sha.AppendData(buffer, 0, n);
                dst.Write(buffer, 0, n);
            }
            dst.Flush(flushToDisk: true);
            return sha.GetHashAndReset();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Hashes what is really on the drive: unbuffered, so Windows can't answer from its memory cache.</summary>
    static unsafe byte[] HashFromDisk(string path, Action<int> tick)
    {
        const int size = 1 << 20;
        const FileOptions noBuffering = (FileOptions)0x20000000;
        void* memory = NativeMemory.AlignedAlloc(size, 4096); // unbuffered reads need aligned memory
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var file = File.OpenHandle(path, options: noBuffering | FileOptions.SequentialScan);
            long length = RandomAccess.GetLength(file);
            for (long at = 0; at < length;)
            {
                var span = new Span<byte>(memory, size);
                int n = RandomAccess.Read(file, span, at);
                if (n == 0) break;
                sha.AppendData(span[..n]);
                at += n;
                tick(n);
            }
            return sha.GetHashAndReset();
        }
        finally { NativeMemory.AlignedFree(memory); }
    }

    static (List<Entry> Files, List<Entry> Dirs) List(string root)
    {
        List<Entry> files = [], dirs = [];
        var pending = new Stack<DirectoryInfo>([new DirectoryInfo(root)]);
        while (pending.TryPop(out var dir))
            foreach (var e in dir.EnumerateFileSystemInfos("*", Everything))
            {
                string rel = Path.GetRelativePath(root, e.FullName);
                if (e.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new ShelfException($"This project contains a link ({rel}), which the SSD can't store. Nothing was moved.");
                var entry = new Entry(rel, e is FileInfo f ? f.Length : 0, e.LastWriteTimeUtc, e.CreationTimeUtc, e.Attributes);
                if (e is DirectoryInfo d) { dirs.Add(entry); pending.Push(d); } else files.Add(entry);
            }
        return (files, dirs);
    }

    static bool Same(List<Entry> a, List<Entry> b) =>
        a.Count == b.Count && a.Select(x => (x.Rel, x.Size, x.Written)).ToHashSet().SetEquals(b.Select(x => (x.Rel, x.Size, x.Written)));

    /// <summary>True when every file still in <paramref name="leftover"/> also exists, unchanged, in <paramref name="full"/>.</summary>
    public static bool IsCoveredBy(string leftover, string full) => List(leftover).Files.All(f =>
    {
        var other = new FileInfo(Path.Combine(full, f.Rel));
        return other.Exists && other.Length == f.Size && (other.LastWriteTimeUtc - f.Written).Duration() < TimeSpan.FromSeconds(2);
    });

    static void CheckSpace(string dest, List<Entry> files, int dirCount)
    {
        string drive = Path.GetPathRoot(Path.GetFullPath(dest))!;
        if (!GetDiskFreeSpace(drive, out uint sectors, out uint bytes, out _, out _)) throw new ShelfException($"{drive} isn't available.");
        // The SSD hands out space in large blocks, so many small files need far more room than their size.
        long block = (long)sectors * bytes;
        long need = files.Sum(f => (f.Size + block - 1) / block * block) + dirCount * block + (64L << 20);
        long free = new DriveInfo(drive).AvailableFreeSpace;
        if (need > free) throw new ShelfException($"Not enough room on {drive} It needs {GitHub.Bytes(need)} and has {GitHub.Bytes(free)} free.");
    }

    [LibraryImport("kernel32", EntryPoint = "GetDiskFreeSpaceW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpace(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint clusters);

    /// <summary>Renaming fails while any program has something open inside, which is exactly what we need to know.</summary>
    static void LockAway(string source, string removing)
    {
        try { Directory.Move(source, removing); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ShelfException($"{Path.GetFileName(source)} is open in another program. Close editors, terminals and Explorer windows using it, then try again.", e);
        }
    }

    public static void MoveBack(string removing, string source) => Retry(() => Directory.Move(removing, source));

    /// <summary>Deletes a folder, including read-only files. Links are removed, never followed.</summary>
    public static void DeleteTree(string root) => Retry(() => { if (Directory.Exists(root)) DeleteOnce(new DirectoryInfo(root)); });

    static void DeleteOnce(DirectoryInfo dir)
    {
        foreach (var e in dir.EnumerateFileSystemInfos("*", Everything))
        {
            if (e is DirectoryInfo d && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)) { DeleteOnce(d); continue; }
            if (e.Attributes.HasFlag(FileAttributes.ReadOnly)) e.Attributes &= ~FileAttributes.ReadOnly;
            e.Delete();
        }
        if (dir.Attributes.HasFlag(FileAttributes.ReadOnly)) dir.Attributes &= ~FileAttributes.ReadOnly;
        dir.Delete();
    }

    /// <summary>Virus scanners and the search indexer hold files for a moment; give them time.</summary>
    static void Retry(Action action)
    {
        for (int attempt = 1; ; attempt++)
            try { action(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 6) { Thread.Sleep(150 * attempt); }
    }
}
