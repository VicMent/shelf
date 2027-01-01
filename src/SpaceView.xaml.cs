using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Shelf;

/// <summary>One line in the list next to the map.</summary>
public record SpaceRow(string Icon, string Name, string Details, long Size, double Share, Brush Fill, Node? Node = null, string? Type = null, string? MoveText = null)
{
    public string SizeText => GitHub.Bytes(Size);
    public string Percent => Share is > 0 and < 0.01 ? "< 1%" : $"{Share * 100:0}%";
    public bool CanOpen => Node != null || Type != null;
    public Visibility ExplorerVisible => Node != null ? Visibility.Visible : Visibility.Hidden;
    // Hidden keeps the columns aligned in the folder list; the other lists have no such column.
    public Visibility MoveVisible => MoveText == null ? Visibility.Collapsed : MoveText == "" ? Visibility.Hidden : Visibility.Visible;
    public string MoveName => $"{MoveText}: {Name}";
    public string? Tip => Node?.Path;
    public string Spoken => $"{Name}, {SizeText}, {Percent}";
    public string ExplorerName => $"Show {Name} in Explorer";
}

/// <summary>What WizTree shows, inside Shelf: every folder, the biggest files and the file types of a whole drive.</summary>
public partial class SpaceView : UserControl
{
    class Drive(string root, bool ssd)
    {
        public string Root => root;
        public bool Ssd => ssd;
        public string Name => root.TrimEnd('\\');
        public string Cache => CacheOf(root);
        /// <summary>Something moved while it was being measured, so that result may already be wrong.</summary>
        public bool Again;
        public Snapshot? Found;
        public Node? At;
        public bool Opened;
        public CancellationTokenSource? Measuring;
        public DateTime Since;
        public string? Problem;

        public void Set(Snapshot found) { At = At == null ? found.Root : found.Find(At.Path); Found = found; }
    }

    static string CacheOf(string path) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shelf", $"space-{path[0]}.bin");

    readonly List<Drive> drives = [];
    Storage? storage;
    readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    Drive? drive;

    public Action<string> Notify { get; set; } = _ => { };
    public Action<Node> Move { get; set; } = _ => { };

    public SpaceView()
    {
        InitializeComponent();
        Map.Picked += n => Go(n.IsFile ? n.Parent! : n);
        Map.Pointed += Point;
        clock.Tick += (_, _) => ShowStatus();
    }

    static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
    Brush Place => Brush(drive?.Ssd == true ? "Ssd" : "Pc");

    // ---- Drives -----------------------------------------------------------------------------------

    /// <summary>Call when the view opens and whenever a drive comes or goes.</summary>
    public void ShowDrives(Storage? storage)
    {
        this.storage = storage;
        var ready = DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady).Select(d => d.Name).ToList();
        foreach (var gone in drives.Where(d => !ready.Contains(d.Root)).ToList()) { gone.Measuring?.Cancel(); drives.Remove(gone); }
        foreach (var root in ready.Where(r => drives.All(d => d.Root != r))) drives.Add(new(root, storage?.Holds(root + "x") == true));
        string system = Path.GetPathRoot(Environment.SystemDirectory)!;
        DriveTabs.Children.Clear();
        foreach (var d in drives)
        {
            var tab = new RadioButton { Style = (Style)FindResource("Tab"), Content = d.Root == system ? $"This PC ({d.Name})" : d.Ssd ? $"SSD ({d.Name})" : d.Name };
            tab.Checked += async (_, _) => await Choose(d);
            DriveTabs.Children.Add(tab);
        }
        int at = Math.Max(0, drives.IndexOf(drive!));
        ((RadioButton)DriveTabs.Children[at]).IsChecked = true;
    }

    async Task Choose(Drive d)
    {
        drive = d;
        if (!d.Opened)
        {
            d.Opened = true;
            Show();
            if (await Task.Run(() => Snapshot.Load(d.Cache)) is { } last) d.Set(last);
            // A minute of reading is fine once a day, not at every visit.
            if (d.Found == null || DateTime.Now - d.Found.When > TimeSpan.FromDays(1)) _ = Measure(d);
        }
        if (drive == d) Show();
    }

    public void Measure() { if (drive != null) _ = Measure(drive); }

    async Task Measure(Drive d)
    {
        if (d.Measuring != null) return;
        using var stop = d.Measuring = new();
        (d.Since, d.Problem) = (DateTime.Now, null);
        clock.Start();
        if (drive == d) Show();
        try
        {
            var found = await Task.Run(() => Scanner.Everything(d.Root, stop.Token));
            d.Set(found);
            Keep(d);
            _ = Task.Run(() => GC.Collect()); // the previous result and millions of read lines, hundreds of MB
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is ShelfException or IOException or UnauthorizedAccessException or FormatException) { d.Problem = e.Message; }
        d.Measuring = null;
        if (drives.All(x => x.Measuring == null)) clock.Stop();
        if (drive == d) Show();
        if (d.Again) { d.Again = false; _ = Measure(d); }
    }

    static void Keep(Drive d)
    {
        var found = d.Found!;
        _ = Task.Run(() => { try { found.Save(d.Cache); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }); // only costs a wait next time
    }

    /// <summary>Shows a finished move at once, without measuring both drives again.</summary>
    public void Moved(string from, string to)
    {
        Node? folder = null;
        foreach (string path in new[] { from, to })
        {
            var d = drives.Find(x => path.StartsWith(x.Root, StringComparison.OrdinalIgnoreCase));
            if (d?.Measuring != null) d.Again = true;
            if (d?.Found is not { } found)
            {
                try { File.Delete(CacheOf(path)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // out of date now
                continue;
            }
            string at = d.At!.Path;
            if (path == from) folder = found.Take(path);
            else if (folder != null) found.Put(path, folder);
            else { _ = Measure(d); continue; }
            d.At = found.Find(at);
            Keep(d);
        }
        if (drive != null) Show();
    }

    /// <summary>What can be done with a folder, or "" when it has to stay where it is.</summary>
    string MoveText(Node n)
    {
        if (n.IsFile || n.Parent == null) return "";
        string path = n.Path;
        if (storage?.Holds(path) == true) return storage.HomeOf(path) != null ? "Bring back" : "";
        return path[0] == Environment.SystemDirectory[0] && !Storage.MustStay(path) ? "Move to SSD" : "";
    }

    public void Stop() { foreach (var d in drives) d.Measuring?.Cancel(); }

    void Measure_Click(object sender, RoutedEventArgs e) { if (drive?.Measuring is { } running) running.Cancel(); else Measure(); }

    // ---- Showing ----------------------------------------------------------------------------------

    void Show()
    {
        ShowStatus();
        bool ready = drive?.Found != null;
        Body.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        if (!ready) return;

        Crumbs.Children.Clear();
        var trail = new List<Node>();
        for (var n = drive!.At; n != null; n = n.Parent) trail.Insert(0, n);
        foreach (var n in trail)
        {
            if (n.Parent != null) Crumbs.Children.Add(new TextBlock { Style = (Style)FindResource("Icon"), Text = "\uE76C", FontSize = 9, Foreground = Brush("Muted") });
            var step = new Button { Style = (Style)FindResource("Bare"), Content = n.Name, FontWeight = n == drive.At ? FontWeights.SemiBold : FontWeights.Normal, Foreground = Brush(n == drive.At ? "Text" : "Muted") };
            step.Click += (_, _) => Go(n);
            Crumbs.Children.Add(step);
        }
        string move = MoveText(drive.At!);
        MoveHere.Visibility = move == "" ? Visibility.Collapsed : Visibility.Visible;
        MoveHere.BorderBrush = Place;
        MoveHere.Content = new TextBlock { Text = move == "Bring back" ? $"Bring {drive.At!.Name} back" : $"Move {drive.At!.Name} to SSD", FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        System.Windows.Automation.AutomationProperties.SetName(MoveHere, ((TextBlock)MoveHere.Content).Text);
        Map.Show(drive.At, Place);
        Point(null, default);
        ShowList();
    }

    void ShowStatus()
    {
        if (drive == null) return;
        bool busy = drive.Measuring != null;
        double passed = (DateTime.Now - drive.Since).TotalSeconds, usual = drive.Found?.Seconds ?? 0;
        Status.Text = busy ? $"Looking at everything on {drive.Name}  ·  {passed:0} s{(usual > 1 ? $" of about {usual:0} s" : "")}"
            : drive.Problem != null ? "That didn't work"
            : drive.Found is { } f ? $"{GitHub.Bytes(f.Root.Size)} on {drive.Name}  ·  looked {(f.When.Date == DateTime.Today ? $"at {f.When:HH:mm}" : Project.Ago(f.When))}" : "";
        Status.Foreground = busy ? Place : Brush("Text");
        MeasureText.Text = busy ? "Stop" : "Look again";
        System.Windows.Automation.AutomationProperties.SetName(MeasureButton, MeasureText.Text);
        MeasureIcon.Text = busy ? "\uE711" : "\uE72C";
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Progress.Fill = Place;
        Progress.Busy = busy;
        Progress.Value = usual > 1 ? Math.Min(0.97, passed / usual) : 1;
        EmptyText.Text = drive.Problem ?? (busy ? $"WizTree is going through every file on this drive. The first time can take a minute or two, longer when your PC is busy. After that this opens straight away." : drive.Opened && drive.Found == null ? "Nothing to show yet. Choose Look again to go through this drive." : "");
        if (drive.Problem != null && drive.Found != null) Notify(drive.Problem);
    }

    void ShowList()
    {
        if (drive is not { At: { } at, Found: { } found }) return;
        SearchBox.Visibility = FilesTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        List<SpaceRow> rows;
        double all = Math.Max(1, at.Size);
        if (FoldersTab.IsChecked == true)
        {
            rows = at.Children.Select(n => new SpaceRow(n.IsFile ? "\uE8A5" : "\uE8B7", n.Name, n.IsFile ? $"Changed {Project.Ago(n.Modified)}" : $"{GitHub.Count(n.Files, "file")}  ·  changed {Project.Ago(n.Modified)}", n.Size, n.Size / all, Place, n, MoveText: MoveText(n))).ToList();
            int small = at.Files - at.Children.Sum(n => n.Files);
            if (small > 0) rows.Add(new("\uE9F9", GitHub.Count(small, "small file"), "Under 1 MB each, directly in this folder", Math.Max(0, at.Size - at.Children.Sum(n => n.Size)), Math.Max(0, (at.Size - at.Children.Sum(n => n.Size)) / all), Brush("Muted"), MoveText: ""));
        }
        else if (FilesTab.IsChecked == true)
        {
            string wanted = Search.Text.Trim();
            rows = at.BigFiles().Where(n => n.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)).OrderByDescending(n => n.Size).Take(500)
                .Select(n => new SpaceRow("\uE8A5", n.Name, $"{n.Parent!.Path}  ·  changed {Project.Ago(n.Modified)}", n.Size, n.Size / all, Place, n)).ToList();
        }
        else
            rows = found.Types.Take(300).Select(t => new SpaceRow("\uE8EC", t.Type == "" ? "No type" : t.Type.ToLowerInvariant(), $"{GitHub.Count(t.Files, "file")} on {drive.Name}", t.Size, t.Size / Math.Max(1.0, found.Root.Size), Place, Type: t.Type)).ToList();
        Nothing.Text = FilesTab.IsChecked == true ? "No files of 1 MB or more here with that name." : "This folder is empty.";
        Nothing.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        List.ItemsSource = rows;
        if (rows.Count > 0) List.ScrollIntoView(rows[0]);
    }

    void Point(Node? node, Rect area)
    {
        Halo.Visibility = node == null ? Visibility.Collapsed : Visibility.Visible;
        if (node != null) { Canvas.SetLeft(Halo, area.X); Canvas.SetTop(Halo, area.Y); (Halo.Width, Halo.Height) = (Math.Max(4, area.Width - 2), Math.Max(4, area.Height - 2)); }
        var shown = node ?? drive?.At;
        MapName.Text = node == null ? "Point at a tile to see what it is, click to open it" : shown!.Path;
        MapSize.Text = shown == null ? "" : GitHub.Bytes(shown.Size);
    }

    // ---- Moving around ----------------------------------------------------------------------------

    void Go(Node folder)
    {
        if (drive == null) return;
        drive.At = folder;
        Show();
    }

    void Row_Click(object sender, RoutedEventArgs e)
    {
        var row = (SpaceRow)((FrameworkElement)sender).DataContext;
        if (row.Type != null) { Search.Text = row.Type; drive!.At = drive.Found!.Root; FilesTab.IsChecked = true; Show(); }
        else if (row.Node is { IsFile: false } folder) Go(folder);
        else if (row.Node != null) Reveal(row.Node);
    }

    void Explorer_Click(object sender, RoutedEventArgs e) { e.Handled = true; Reveal(((SpaceRow)((FrameworkElement)sender).DataContext).Node!); }

    void Move_Click(object sender, RoutedEventArgs e) { e.Handled = true; Move(((SpaceRow)((FrameworkElement)sender).DataContext).Node!); }
    void MoveHere_Click(object sender, RoutedEventArgs e) => Move(drive!.At!);

    void Reveal(Node node)
    {
        if (!Path.Exists(node.Path)) { Notify($"{node.Name} isn't there any more. Choose Look again to update this list."); return; }
        Process.Start("explorer.exe", $"/select,\"{node.Path}\"");
    }

    void List_Checked(object sender, RoutedEventArgs e) => ShowList();
    void Search_Changed(object sender, TextChangedEventArgs e) { SearchHint.Visibility = Search.Text == "" ? Visibility.Visible : Visibility.Hidden; ShowList(); }

    void Up() { if (drive?.At?.Parent is { } parent) Go(parent); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.Key == Key.Back && e.OriginalSource is not TextBox) { Up(); e.Handled = true; } base.OnKeyDown(e); }
    protected override void OnMouseDown(MouseButtonEventArgs e) { if (e.ChangedButton == MouseButton.XButton1) { Up(); e.Handled = true; } base.OnMouseDown(e); }
}
