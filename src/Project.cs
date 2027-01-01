using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace Shelf;

/// <summary>One row in the window.</summary>
public class Project : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed() => PropertyChanged?.Invoke(this, new(null)); // a row is small; refreshing all of it is cheap

    public required string Path { get; init; }
    public StoredProject? Stored { get; init; }
    public long Size { get; private set; }
    public int Files { get; private set; }
    public DateTime Modified { get; private set; }
    public double Share { get; private set; }
    public GitHubState? GitHub { get; private set; }
    /// <summary>The same project is also on the other drive.</summary>
    public bool Twin { get; private set; }

    /// <summary>Folders that depend on this project in git; looked up beforehand so the move question opens at once.</summary>
    public List<string> Linked { get; set; } = [];

    public void Measure(long size, int files, DateTime modified) { (Size, Files, Modified) = (size, files, modified); Changed(); }
    public void Compare(double share, bool twin) { (Share, Twin) = (share, twin); Changed(); }
    public void SetGitHub(GitHubState? state) { GitHub = state; Changed(); }

    // ---- What the row shows ----
    public string Name => System.IO.Path.GetFileName(Stored?.Info.OriginalPath ?? Path);
    public string SizeText => Shelf.GitHub.Bytes(Size);
    public string Details => Stored is { } s && s.Info.StoredAt != default ? $"Stored {Ago(s.Info.StoredAt)}  ·  from {System.IO.Path.GetDirectoryName(s.Info.OriginalPath)}" : $"Changed {Ago(Modified)}  ·  {System.IO.Path.GetDirectoryName(Path)}";
    public Brush PlaceBrush => Res(Stored == null ? "Pc" : "Ssd");
    public string TwinText => !Twin ? "" : Stored == null ? "Also on the SSD  ·  " : "Also on this PC  ·  ";
    public Brush TwinBrush => Res(Stored == null ? "Ssd" : "Pc");
    public string MoveText => Stored != null ? "Bring back" : Twin ? "Free up space" : "Move to SSD";
    public Visibility MoveVisible => Stored != null && Twin ? Visibility.Hidden : Visibility.Visible; // it's already back
    public string MoveIcon => Stored == null ? "\uE76C" : "\uE76B";
    public Visibility BackupVisible => Stored == null ? Visibility.Visible : Visibility.Hidden; // hidden keeps the columns aligned

    public string GitHubText => GitHub?.Headline ?? "Checking GitHub…";
    public double GitHubOpacity => GitHub == null ? 0.55 : 1;
    // Shape as well as colour, so the state is readable without seeing colours.
    public string GitHubIcon => GitHub?.Level switch { Coverage.Full => "\uE73E", Coverage.Partial => "\uE7BA", Coverage.None => "\uE711", Coverage.Unknown => "\uE9CE", _ => "\uE895" };
    public Brush GitHubBrush => Res(GitHub?.Level switch { Coverage.Full => "Good", Coverage.Partial => "Warn", Coverage.None => "Bad", _ => "Muted" });
    public string GitHubTip => GitHub switch
    {
        null => "Asking GitHub what it has",
        { Level: Coverage.None } => "There is no copy of this project on GitHub.",
        { Level: Coverage.Full } => "Everything in this project is on GitHub.\nClick to open it.",
        { Level: Coverage.Unknown } => GitHub.Headline + ".",
        _ => string.Join("\n", GitHub.Gaps.Select(g => "•  " + g)) + "\nClick to open it on GitHub.",
    };

    // ---- Work in progress ----
    public CancellationTokenSource? Work { get; private set; }
    public bool Idle => Work == null;
    public Visibility WorkVisible => Idle ? Visibility.Collapsed : Visibility.Visible;
    public double Fraction { get; private set; }
    public bool Waiting { get; private set; }
    public string Status { get; private set; } = "";
    public string Current { get; private set; } = "";
    public Visibility CancelVisible => CanCancel ? Visibility.Visible : Visibility.Collapsed;
    public bool CanCancel { get; private set; }

    public CancellationToken Begin(string status) { Work = new(); CanCancel = true; Show(0, status, "", waiting: true); return Work.Token; }
    public void Show(double fraction, string status, string current = "", bool waiting = false) { (Fraction, Status, Current, Waiting) = (fraction, status, current, waiting); Changed(); }
    public void Cancel() { Work?.Cancel(); CanCancel = false; Show(Fraction, "Stopping and cleaning up…", "", waiting: true); }
    public void End() { Work = null; CanCancel = false; Changed(); }

    static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

    public static string Ago(DateTime t) => (DateTime.Now - t) switch
    {
        { TotalHours: < 1 } => "just now",
        _ when t.Date == DateTime.Today => "today",
        _ when t.Date == DateTime.Today.AddDays(-1) => "yesterday",
        { TotalDays: < 14 } d => $"{(int)(DateTime.Today - t.Date).TotalDays} days ago",
        { TotalDays: < 60 } d => $"{(int)(d.TotalDays / 7)} weeks ago",
        { TotalDays: < 730 } d => $"{(int)(d.TotalDays / 30.4)} months ago",
        var d => $"{(int)(d.TotalDays / 365)} years ago",
    };
}

/// <summary>A folder Shelf searches for projects, shown with its own live state.</summary>
public class Place(string path, bool onSsd) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path => path;
    public bool OnSsd => onSsd;
    public Brush Fill => Res(onSsd ? "Ssd" : "Pc");
    public string Text { get; private set; } = "Searching…";
    public bool Searching { get; private set; } = true;
    /// <summary>Keeps the end of a long path, which is the part that tells folders apart.</summary>
    public string Short => path.Length <= 36 ? path : $@"{System.IO.Path.GetPathRoot(path)}…\{System.IO.Path.GetFileName(path)}";
    public Visibility BarVisible => Searching ? Visibility.Visible : Visibility.Hidden;
    public Brush Edge => Searching ? Fill : Brushes.Transparent;
    public Brush TextBrush { get; private set; } = Res(onSsd ? "Ssd" : "Pc");

    public void Done(string text, bool good = true) { (Text, Searching, TextBrush) = (text, false, Res(good ? "Muted" : "Warn")); PropertyChanged?.Invoke(this, new(null)); }

    static Brush Res(string key) => (Brush)Application.Current.FindResource(key);
}

public class Settings
{
    public record Known(string Path, long Size, int Files, DateTime Modified, GitHubState? GitHub);

    public List<string> Places { get; set; } = new[] { @"C:\Projects", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", "repos") }.Where(Directory.Exists).ToList();
    /// <summary>The previous scan, so the window is never empty while a new one runs.</summary>
    public List<Known> Last { get; set; } = [];

    static readonly string? Test = Environment.GetEnvironmentVariable("SHELF_PLACES");
    static readonly string FilePath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Shelf", "settings.json");

    public static Settings Load()
    {
        if (Test != null) return new() { Places = [.. Test.Split(';')] };
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        if (Test != null) return;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }
}
