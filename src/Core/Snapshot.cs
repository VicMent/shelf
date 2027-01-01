namespace Shelf;

/// <summary>A folder, or a file big enough to matter. Size is the space it really takes on the drive.</summary>
public class Node(string name, Node? parent, bool isFile, long size, int files, DateTime modified)
{
    static readonly List<Node> None = [];
    List<Node>? children;

    public string Name { get; private set; } = name;
    public Node? Parent { get; private set; } = parent;
    public bool IsFile => isFile;
    public long Size { get; private set; } = size;
    public int Files { get; private set; } = files;
    public DateTime Modified => modified;
    /// <summary>Largest first.</summary>
    public IReadOnlyList<Node> Children => children ?? None;
    public string Path => Parent == null ? Name : System.IO.Path.Combine(Parent.Path, Name);

    public void Add(Node child) => (children ??= []).Add(child);
    public void Sort() => children?.Sort((a, b) => b.Size.CompareTo(a.Size));

    /// <summary>Hangs this folder somewhere else, or nowhere, and corrects every total above it.</summary>
    public void MoveTo(Node? target, string newName)
    {
        Parent?.children!.Remove(this);
        for (var n = Parent; n != null; n = n.Parent) { n.Size -= Size; n.Files -= Files; n.Parent?.Sort(); }
        (Parent, Name) = (target, newName);
        target?.Add(this);
        for (var n = target; n != null; n = n.Parent) { n.Size += Size; n.Files += Files; n.Sort(); n.Parent?.Sort(); }
    }

    public IEnumerable<Node> BigFiles() => Children.SelectMany(c => c.IsFile ? [c] : c.BigFiles());
}

public record TypeTotal(string Type, long Size, int Files);

/// <summary>What was on a drive at one moment.</summary>
public record Snapshot(Node Root, List<TypeTotal> Types, DateTime When, double Seconds)
{
    /// <summary>shortcut: smaller files only count in their folder's total and in Types; lower this if single small files matter.</summary>
    public const long BigFile = 1 << 20;
    const string Format = "shelf-space-1";

    public static Snapshot Build(IEnumerable<string> lines)
    {
        Node? root = null;
        var folders = new Dictionary<string, Node>();
        var types = new Dictionary<string, (long Size, int Files)>(StringComparer.OrdinalIgnoreCase);
        var byPath = folders.GetAlternateLookup<ReadOnlySpan<char>>();
        var byType = types.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var r in Scanner.Rows(lines))
        {
            bool folder = r.Path.EndsWith('\\');
            var path = folder ? r.Path.AsSpan(0, r.Path.Length - 1) : r.Path;
            int cut = path.LastIndexOf('\\');
            if (!folder)
            {
                var type = Path.GetExtension(path);
                byType.TryGetValue(type, out var t);
                byType[type] = (t.Size + r.Allocated, t.Files + 1);
                if (r.Allocated < BigFile) continue;
            }
            Node? parent = null;
            if (root != null && !byPath.TryGetValue(path[..Math.Max(cut, 0)], out parent)) continue; // WizTree lists every parent first
            var node = new Node(root == null ? r.Path : path[(cut + 1)..].ToString(), parent, !folder, r.Allocated, folder ? r.Files : 1, r.Modified);
            root ??= node;
            parent?.Add(node);
            if (folder) byPath[path] = node;
        }
        if (root == null) throw new ShelfException("WizTree found nothing there.");
        foreach (var f in folders.Values) f.Sort();
        return new(root, types.Select(t => new TypeTotal(t.Key, t.Value.Size, t.Value.Files)).OrderByDescending(t => t.Size).ToList(), DateTime.Now, 0);
    }

    /// <summary>The folder at <paramref name="path"/>, or the closest one above it that still exists.</summary>
    public Node Find(string path)
    {
        var at = Root;
        foreach (var part in Path.GetRelativePath(Root.Path, path).Split('\\'))
            if (at.Children.FirstOrDefault(c => !c.IsFile && c.Name.Equals(part, StringComparison.OrdinalIgnoreCase)) is { } next) at = next; else break;
        return at;
    }

    /// <summary>Takes a moved folder out. Null when it isn't in here. (shortcut: Types keep their old totals until the drive is measured again.)</summary>
    public Node? Take(string path)
    {
        lock (Root)
        {
            var node = Find(path);
            if (node == Root || !node.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) return null;
            node.MoveTo(null, node.Name);
            return node;
        }
    }

    /// <summary>Adds a folder that was just moved here, with the folders leading to it.</summary>
    public void Put(string path, Node folder)
    {
        lock (Root)
        {
            var at = Find(path);
            if (at.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) return; // joined with one that was already there
            var missing = Path.GetRelativePath(at.Path, path).Split('\\');
            foreach (var name in missing[..^1]) { var next = new Node(name, at, false, 0, 0, DateTime.Now); at.Add(next); at = next; }
            folder.MoveTo(at, missing[^1]);
        }
    }

    // ---- Kept between runs, so the view opens at once ----

    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using (var w = new BinaryWriter(new BufferedStream(File.Create(file + ".new"), 1 << 16)))
        {
            w.Write(Format); w.Write(When.Ticks); w.Write(Seconds); w.Write(Types.Count);
            foreach (var t in Types) { w.Write(t.Type); w.Write(t.Size); w.Write(t.Files); }
            lock (Root) Write(Root);
            void Write(Node n)
            {
                w.Write(n.Name); w.Write(n.IsFile); w.Write(n.Size); w.Write(n.Files); w.Write(n.Modified.Ticks); w.Write(n.Children.Count);
                foreach (var c in n.Children) Write(c);
            }
        }
        File.Move(file + ".new", file, overwrite: true);
    }

    /// <returns>null when there is none, or it can't be read; then the drive is simply measured again.</returns>
    public static Snapshot? Load(string file)
    {
        try
        {
            using var r = new BinaryReader(new BufferedStream(File.OpenRead(file), 1 << 16));
            if (r.ReadString() != Format) return null;
            var (when, seconds) = (new DateTime(r.ReadInt64()), r.ReadDouble());
            var types = new List<TypeTotal>();
            for (int i = r.ReadInt32(); i > 0; i--) types.Add(new(r.ReadString(), r.ReadInt64(), r.ReadInt32()));
            return new(Get(null), types, when, seconds);
            Node Get(Node? parent)
            {
                var n = new Node(r.ReadString(), parent, r.ReadBoolean(), r.ReadInt64(), r.ReadInt32(), new DateTime(r.ReadInt64()));
                for (int i = r.ReadInt32(); i > 0; i--) n.Add(Get(n));
                return n;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or FormatException) { return null; }
    }
}
