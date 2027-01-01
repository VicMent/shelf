using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;

namespace Shelf;

public partial class MainWindow : Window
{
    readonly Settings settings = Settings.Load();
    readonly ObservableCollection<Project> onPc = [], onSsd = [], jobs = [];
    readonly SemaphoreSlim oneAtATime = new(1);
    readonly DispatcherTimer driveChange = new() { Interval = TimeSpan.FromSeconds(1.5) };
    readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    Dictionary<string, FolderInfo> folders = new(StringComparer.OrdinalIgnoreCase);
    Storage? storage;
    Project? pointedAt, moving, running;
    bool scanning, closing, askingToClose;
    readonly CancellationTokenSource leaving = new();
    int rowsShown, checks;

    public MainWindow()
    {
        InitializeComponent();
        PcList.ItemsSource = onPc;
        SsdList.ItemsSource = onSsd;
        JobList.ItemsSource = jobs;
        foreach (var k in settings.Last.Where(k => Directory.Exists(k.Path)))
        {
            var p = new Project { Path = k.Path };
            p.Measure(k.Size, k.Files, k.Modified);
            p.SetGitHub(k.GitHub);
            onPc.Add(p);
        }
        for (int i = 0; i < 5; i++) Skeleton.Children.Add(new Border { Height = 72, CornerRadius = new(12), Background = Brush("Surface"), Margin = new(0, 0, 0, 8), Opacity = 1 - i * 0.18 });
        driveChange.Tick += async (_, _) => { driveChange.Stop(); if (Space.IsVisible) Space.ShowDrives(storage); if (Storage.Find(settings.Places)?.Root != storage?.Root || storage?.Connected == false) await Refresh(); };
        toastTimer.Tick += async (_, _) => { toastTimer.Stop(); await Motion.Leave(Toast); Toast.Visibility = Visibility.Collapsed; };
        Space.Notify = text => ShowToast(text, good: false);
        Space.Move = MoveFolder;
        Loaded += async (_, _) => await Refresh();
    }

    static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);

    // ---- Scanning ---------------------------------------------------------------------------------

    async Task Refresh()
    {
        if (scanning || Working) return;
        scanning = true;
        storage = Storage.Find(settings.Places);
        // Same-named folders on the SSD are searched too, so projects put there by hand show up.
        var places = settings.Places.Where(p => storage?.Holds(p) != true).Select(p => new Place(p, onSsd: false))
            .Concat((storage?.Mirrors ?? []).Where(m => Directory.Exists(m.Ssd)).Select(m => new Place(m.Ssd, onSsd: true))).ToList();
        PlaceList.ItemsSource = places;
        Say($"Searching {GitHub.Count(places.Count, "folder")} for projects…", busy: true);
        ShowScanning(true);
        bool finished = false;
        try
        {
            if (storage != null && await Task.Run(storage.Recover) is { Count: > 0 } stuck)
                await Tell("An earlier move left something behind", "Shelf wasn't sure these could be removed, so it kept them. Check them yourself:", stuck);
            ShowStored();
            ShowDrives();

            var found = new Dictionary<string, FolderInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var scan in await Task.WhenAll(places.Select(Search)))
                foreach (var (path, info) in scan) found[path] = info;
            folders = found;

            ShowStored();

            var projects = places.Where(p => !p.OnSsd).SelectMany(p => ProjectsIn(p.Path, found)).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).OrderByDescending(f => f.Size).ToList();
            foreach (var gone in onPc.Where(p => !projects.Any(f => f.Path.Equals(p.Path, StringComparison.OrdinalIgnoreCase))).ToList()) onPc.Remove(gone);
            for (int i = 0; i < projects.Count; i++)
            {
                var f = projects[i];
                var row = onPc.FirstOrDefault(p => p.Path.Equals(f.Path, StringComparison.OrdinalIgnoreCase));
                if (row == null) onPc.Insert(i, row = new Project { Path = f.Path });
                else if (onPc.IndexOf(row) != i) onPc.Move(onPc.IndexOf(row), i);
                row.Measure(f.Size, f.Files, f.Modified);
            }
            ShowDrives();
            finished = true;
        }
        catch (OperationCanceledException) { return; } // Shelf is closing
        catch (ShelfException e) { Say("The search didn't finish", busy: false); await Tell("The search didn't finish", e.Message); }
        finally { scanning = false; ShowScanning(false); }

        int run = ++checks, done = 0;
        var all = onPc.ToList();
        void Count() { if (run == checks && finished && !scanning) Say($"Checking what's on GitHub: {done} of {all.Count}", busy: true); }
        Count();
        await GitHub.FindAccount();
        ShowAccount();
        await CheckGitHub(all, () => { done++; Count(); });
        if (run == checks && finished && !scanning) Say($"Found {GitHub.Count(all.Count, "project")} here and {onSsd.Count} on the SSD at {DateTime.Now:HH:mm}", busy: false);
        Remember();
    }

    /// <summary>One line that always says what Shelf is doing right now.</summary>
    void Say(string text, bool busy)
    {
        Summary.Text = text;
        Summary.Foreground = Brush(busy ? "Pc" : "Text");
    }

    async Task<Dictionary<string, FolderInfo>> Search(Place place)
    {
        if (!Directory.Exists(place.Path)) { place.Done("Folder not found", good: false); return []; }
        try
        {
            var found = await Scanner.Scan(place.Path, leaving.Token);
            var projects = ProjectsIn(place.Path, found).ToList();
            place.Done(projects.Count == 0 ? "No projects here" : $"{GitHub.Count(projects.Count, "project")}, {GitHub.Bytes(projects.Sum(p => p.Size))}");
            return found;
        }
        catch (ShelfException) { place.Done("Couldn't be searched", good: false); throw; }
    }

    /// <summary>Each folder directly inside a place is a project, except Shelf itself.</summary>
    static IEnumerable<FolderInfo> ProjectsIn(string place, Dictionary<string, FolderInfo> found) => found.Values
        .Where(f => place.Equals(System.IO.Path.GetDirectoryName(f.Path), StringComparison.OrdinalIgnoreCase))
        .Where(f => !f.Path.EndsWith(Transfer.Removing) && !AppContext.BaseDirectory.StartsWith(f.Path + "\\", StringComparison.OrdinalIgnoreCase));

    async Task CheckGitHub(List<Project> projects, Action? checkedOne = null)
    {
        using var few = new SemaphoreSlim(4);
        await Task.WhenAll(projects.Select(async p =>
        {
            await few.WaitAsync();
            try { if (Directory.Exists(p.Path)) { p.Linked = await Task.Run(() => GitHub.LinkedFolders(p.Path)); p.SetGitHub(await Task.Run(() => GitHub.Check(p.Path, folders))); } }
            catch (Exception e) when (e is ShelfException or IOException or UnauthorizedAccessException or Win32Exception) { p.SetGitHub(new(Coverage.Unknown, "Couldn't check", [e.Message], null)); }
            finally { few.Release(); checkedOne?.Invoke(); }
        }));
    }

    void Remember()
    {
        settings.Last = onPc.Select(p => new Settings.Known(p.Path, p.Size, p.Files, p.Modified, p.GitHub)).ToList();
        try { settings.Save(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // only costs a slower start next time
    }

    void ShowStored()
    {
        onSsd.Clear();
        // One without a note only has a size once its folder was searched.
        foreach (var row in (storage?.Stored() ?? []).Where(s => s.Info.StoredAt != default || folders.ContainsKey(s.Folder)).Select(StoredRow).OrderByDescending(r => r.Size)) onSsd.Add(row);
    }

    Project StoredRow(StoredProject s)
    {
        var p = new Project { Path = s.Folder, Stored = s };
        if (s.Info.StoredAt == default && folders.TryGetValue(s.Folder, out var f)) p.Measure(f.Size, f.Files, f.Modified);
        else p.Measure(s.Info.Size, s.Info.Files, s.Info.Modified);
        p.SetGitHub(s.Info.GitHub ?? new(Coverage.Unknown, "GitHub not checked", [], null));
        return p;
    }

    void ShowScanning(bool on)
    {
        RescanText.Text = on ? "Searching…" : "Search again";
        RescanButton.IsEnabled = !on;
        Skeleton.Visibility = on && onPc.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Motion.On)
        {
            RescanIcon.RenderTransform.BeginAnimation(RotateTransform.AngleProperty, on ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever } : null);
            Skeleton.BeginAnimation(OpacityProperty, on ? new DoubleAnimation(1, 0.45, TimeSpan.FromMilliseconds(800)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever } : null);
        }
        ShowDrives();
    }

    // ---- The two drives at the top ----------------------------------------------------------------

    void ShowDrives()
    {
        long pcProjects = onPc.Sum(p => p.Size), ssdProjects = onSsd.Sum(p => p.Size);
        long largest = Math.Max(1, onPc.Concat(onSsd).Select(p => p.Size).DefaultIfEmpty(1).Max());
        foreach (var p in onPc) p.Compare((double)p.Size / largest, TwinOf(p) != null);
        foreach (var p in onSsd) p.Compare((double)p.Size / largest, onPc.Any(x => x.Path.Equals(p.Stored!.Info.OriginalPath, StringComparison.OrdinalIgnoreCase)));

        // What the pointed-at (or running) move will do; positive means towards the SSD.
        var preview = moving ?? pointedAt;
        long shift = preview == null || storage?.Connected != true ? 0 : preview.Stored == null ? preview.Size : -preview.Size;
        double turn = shift < 0 ? 180 : 0;
        ShowDrive(new DriveInfo(Environment.SystemDirectory), pcProjects, -shift, PcFree, PcAfter, PcTotal, PcBar);
        Arrow.Foreground = shift == 0 ? Brush("Other") : Brush(shift > 0 ? "Pc" : "Ssd");
        Arrow.RenderTransform.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(turn, TimeSpan.FromMilliseconds(Motion.On ? 250 : 0)) { EasingFunction = Motion.Ease });

        bool connected = storage?.Connected == true;
        if (connected)
        {
            var drive = new DriveInfo(System.IO.Path.GetPathRoot(storage!.Root)!);
            SsdName.Text = drive.VolumeLabel is { Length: > 0 } label ? $"SSD ({label})" : "SSD";
            ShowDrive(drive, ssdProjects, preview?.Twin == true ? 0 : shift, SsdFree, SsdAfter, SsdTotal, SsdBar);
        }
        else
        {
            (SsdName.Text, SsdFree.Text, SsdAfter.Text, SsdTotal.Text) = ("SSD", "Not connected", "", "");
            (SsdBar.Base, SsdBar.Value, SsdBar.Ghost) = (0, 0, 0);
        }

        PcCount.Text = onPc.Count == 0 ? "" : $"{GitHub.Count(onPc.Count, "project")}, {GitHub.Bytes(pcProjects)}";
        SsdCount.Text = onSsd.Count == 0 ? "" : $"{GitHub.Count(onSsd.Count, "project")}, {GitHub.Bytes(ssdProjects)}";
        PcEmpty.Visibility = onPc.Count == 0 && !scanning ? Visibility.Visible : Visibility.Collapsed;
        SsdEmpty.Visibility = onSsd.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SsdEmpty.Text = connected ? "Nothing stored yet. Projects you move to the SSD wait here until you bring them back." : "Plug in your SSD to see and bring back what's stored there.";
    }

    /// <summary>The copy of a PC project that is already on the SSD.</summary>
    string? TwinOf(Project p) => onSsd.FirstOrDefault(s => s.Stored!.Info.OriginalPath.Equals(p.Path, StringComparison.OrdinalIgnoreCase))?.Path ?? (jobs.Contains(p) ? storage?.CopyOf(p.Path) : null);

    static void ShowDrive(DriveInfo drive, long projects, long change, TextBlock free, TextBlock after, TextBlock total, Bar bar)
    {
        long size, left;
        try { (size, left) = (drive.TotalSize, drive.AvailableFreeSpace); } catch (IOException) { return; } // unplugged this instant
        projects = Math.Min(projects, size - left);
        free.Text = GitHub.Bytes(left) + " free";
        after.Text = change == 0 ? "" : $"{(change < 0 ? "+" : "−")}{GitHub.Bytes(Math.Abs(change))}";
        total.Text = "of " + GitHub.Bytes(size);
        bar.Base = (double)(size - left - projects) / size;
        bar.Value = (double)projects / size;
        bar.Ghost = (double)change / size;
    }

    void Move_Enter(object sender, RoutedEventArgs e) { pointedAt = Row(sender); ShowDrives(); }
    // Focus also returns here when a sheet closes; only preview when the user is really using the keyboard.
    void Move_Focus(object sender, RoutedEventArgs e) { if (InputManager.Current.MostRecentInputDevice is KeyboardDevice) Move_Enter(sender, e); }
    void Move_Leave(object sender, RoutedEventArgs e) { pointedAt = null; ShowDrives(); }
    static Project Row(object sender) => (Project)((FrameworkElement)sender).DataContext;

    void Row_Loaded(object sender, RoutedEventArgs e) => Motion.Enter((FrameworkElement)sender, 10, Math.Min(rowsShown++, 10) * 30);

    // ---- Moving -----------------------------------------------------------------------------------

    bool Working => onPc.Concat(onSsd).Concat(jobs).Any(p => !p.Idle);

    async void Move_Click(object sender, RoutedEventArgs e) => await Move(Row(sender));

    /// <summary>Any folder in the drive view moves exactly like a project does.</summary>
    async void MoveFolder(Node folder)
    {
        string path = folder.Path;
        bool Same(string a) => a.Equals(path, StringComparison.OrdinalIgnoreCase);
        if (jobs.Any(j => Same(j.Path)) || onPc.Concat(onSsd).Any(x => Same(x.Path) && !x.Idle)) { ShowToast($"{folder.Name} is already being moved.", good: false); return; }
        if (storage?.Connected != true) { await Tell("Your SSD isn't connected", "Plug it in and Shelf will notice by itself."); return; }
        if (!Directory.Exists(path)) { ShowToast($"{folder.Name} isn't there any more. Choose Look again to update this list.", good: false); return; }

        string? home = storage.HomeOf(path);
        var p = onPc.Concat(onSsd).FirstOrDefault(x => Same(x.Path))
            ?? new Project { Path = path, Stored = home == null ? null : storage.Stored().Find(s => Same(s.Folder)) ?? new(path, new(home, folder.Size, folder.Files, default, folder.Modified)) };
        if (p.Size == 0) { p.Measure(folder.Size, folder.Files, folder.Modified); p.Compare(1, home == null && storage.CopyOf(path) != null); }
        jobs.Add(p);
        try
        {
            if (home != null)
            {
                p.SetGitHub(p.GitHub ?? new(Coverage.Unknown, "GitHub not checked", [], null));
                if (!await Ask($"Bring {p.Name} back?", [Paragraph($"{p.SizeText} goes to {home} and leaves the SSD.")], "Bring back")) return;
            }
            else if (p.GitHub == null) await CheckGitHub([p]);
            await Move(p);
        }
        finally { jobs.Remove(p); }
        // The project list may contain it, or be inside it.
        string pc = home ?? path;
        if (settings.Places.Any(x => (x + "\\").StartsWith(pc + "\\", StringComparison.OrdinalIgnoreCase) || (pc + "\\").StartsWith(x + "\\", StringComparison.OrdinalIgnoreCase))) await Refresh();
    }

    async Task Move(Project p)
    {
        if (storage?.Connected != true) { await Tell("Your SSD isn't connected", "Plug it in and Shelf will notice by itself."); return; }
        if (p.Stored == null && !await (p.Twin ? ConfirmFree(p) : ConfirmStore(p))) return;

        var target = storage;
        await Work(p, async ct =>
        {
            var clock = Stopwatch.StartNew();
            var progress = new Progress<TransferProgress>(t =>
            {
                if (p.Idle || ct.IsCancellationRequested) return;
                double f = t.Fraction, seconds = clock.Elapsed.TotalSeconds;
                string left = f > 0.02 && seconds > 3 && f < 1 ? "  ·  " + TimeLeft(seconds * (1 - f) / f) : "";
                p.Show(f, f >= 1 ? "Every file checked. Tidying up…" : $"{f * 100:0}%  ·  Copying and checking{left}", t.Current, waiting: f >= 1);
                (Taskbar.ProgressState, Taskbar.ProgressValue) = (TaskbarItemProgressState.Normal, f);
            });
            bool bothVersions = false;
        again:
            moving = p;
            string? twinPath = p.Stored == null ? TwinOf(p) : null;
            ShowDrives();
            p.Show(0, "Getting ready…", waiting: true);
            try
            {
                string? leftover = p.Stored is { } stored
                    ? await target.BringBack(stored, progress, ct)
                    : twinPath is { } twin && !bothVersions
                    ? await target.Merge(p.Path, twin, progress, ct)
                    : await target.Store(p.Path, p.Size, p.Files, p.Modified, progress, ct, p.GitHub);
                p.End();
                Relocate(p, target, bothVersions ? null : twinPath);
                if (leftover != null) await Tell("Moved, but some leftovers remain", "Everything arrived safely. A few files at the old place couldn't be deleted yet; Shelf tries again next time it starts:", [leftover]);
                else ShowToast(p.Stored == null ? $"{p.Name} is safely on the SSD. {p.SizeText} freed." : $"{p.Name} is back in {System.IO.Path.GetDirectoryName(p.Stored.Info.OriginalPath)}.");
            }
            catch (DifferentVersion d)
            {
                p.Show(0, "Waiting for your answer…", waiting: true);
                if (!await Ask($"The SSD has another version of {p.Name}", [Paragraph($"{d.Message} Nothing was removed or replaced."), Paragraph("Shelf can store this PC's version next to the one that's already there, so you keep both.")], "Keep both on the SSD")) return;
                ct.ThrowIfCancellationRequested();
                bothVersions = true;
                clock.Restart();
                goto again;
            }
            finally { moving = null; Taskbar.ProgressState = TaskbarItemProgressState.None; }
        });
    }

    void Relocate(Project p, Storage target, string? twin)
    {
        if (p.Stored is { } s)
        {
            onSsd.Remove(p);
            var row = new Project { Path = s.Info.OriginalPath };
            row.Measure(p.Size, p.Files, p.Modified);
            Space.Moved(p.Path, row.Path);
            if (settings.Places.Contains(System.IO.Path.GetDirectoryName(row.Path)!, StringComparer.OrdinalIgnoreCase)) // else it isn't one of the projects
            {
                Insert(onPc, row);
                _ = CheckGitHub([row]);
            }
        }
        else
        {
            onPc.Remove(p);
            var copies = target.Stored().Where(x => x.Info.OriginalPath.Equals(p.Path, StringComparison.OrdinalIgnoreCase)).ToList();
            if ((twin ?? copies.MaxBy(x => x.Info.StoredAt)?.Folder) is { } there) Space.Moved(p.Path, there);
            foreach (var copy in copies.Where(x => !onSsd.Any(o => o.Path == x.Folder))) Insert(onSsd, StoredRow(copy));
        }
        Remember();
        ShowDrives();
    }

    static void Insert(ObservableCollection<Project> list, Project p) => list.Insert(list.TakeWhile(x => x.Size > p.Size).Count(), p);

    static string TimeLeft(double seconds) => seconds switch { < 10 => "a few seconds left", < 90 => $"about {Math.Ceiling(seconds / 10) * 10:0} seconds left", < 5400 => $"about {seconds / 60:0} minutes left", _ => $"about {seconds / 3600:0.0} hours left" };

    /// <summary>Runs one job at a time; others wait their turn, visibly.</summary>
    async Task Work(Project p, Func<CancellationToken, Task> job)
    {
        if (!p.Idle) return;
        var ct = p.Begin("Getting ready…");
        bool started = false;
        try
        {
            var turn = oneAtATime.WaitAsync(ct);
            // The running job's own row can be on the other tab, so the waiting one shows that it's still going.
            while (!turn.IsCompleted)
            {
                p.Show(0, $"Waiting for {running!.Name}  ·  {running.Status}", waiting: true);
                await Task.WhenAny(turn, Task.Delay(500));
            }
            await turn;
            started = true;
            running = p;
            SetThreadExecutionState(0x80000001); // keep the PC awake while files are moving
            await job(ct);
        }
        catch (OperationCanceledException) { ShowToast($"Stopped. The files in {p.Name} are unchanged.", good: false); }
        catch (ShelfException e) { p.End(); await Tell($"{p.Name} wasn't changed", e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception) { p.End(); await Tell("Something went wrong", e.Message); }
        finally
        {
            p.End();
            if (started) { SetThreadExecutionState(0x80000000); oneAtATime.Release(); }
            ShowDrives();
        }
    }

    IEnumerable<UIElement> Used(Project p)
    {
        if (jobs.Contains(p) && !onPc.Contains(p)) yield return Point("\uE7BA", "Warn", "If a program uses this folder, that program won't find it until you bring it back.");
        if (Environment.GetEnvironmentVariable("OneDrive") is { Length: > 0 } cloud && p.Path.StartsWith(cloud + "\\", StringComparison.OrdinalIgnoreCase)) yield return Point("\uE7BA", "Warn", "It's in OneDrive, so it also disappears from OneDrive online and on your other devices.");
    }

    Task<bool> ConfirmFree(Project p) => Ask($"Free up {p.SizeText}?",
    [
        Paragraph($"{p.Name} is already on the SSD, in {System.IO.Path.GetDirectoryName(TwinOf(p)!)}. You don't need to copy it again."),
        Point("\uE73E", "Good", "Shelf compares every file on both drives and adds what the SSD is missing. Only when everything matches does it leave this PC."),
        .. p.GitHub?.Level is Coverage.Full ? Array.Empty<UIElement>() : [Point("\uE7BA", "Warn", "Not everything in it is on GitHub, so the SSD will hold the only copy.")],
        .. p.Linked.Count == 0 ? Array.Empty<UIElement>() : [Point("\uE7BA", "Warn", "Git stops working in these linked folders until you bring the project back:"), .. p.Linked.Select(l => Sub(l))],
        .. Used(p),
    ], "Check and free up");

    async Task<bool> ConfirmStore(Project p)
    {
        var body = new List<UIElement> { Paragraph($"{p.SizeText} leaves this PC. You can bring it back to the same place whenever you want.") };
        if (p.GitHub?.Level is Coverage.Full) body.Add(Point("\uE73E", "Good", "Everything is also on GitHub."));
        else
        {
            body.Add(Point("\uE7BA", "Warn", p.GitHub?.Level switch
            {
                Coverage.None => "It isn't on GitHub, so the SSD will hold the only copy.",
                Coverage.Partial => "The SSD will hold the only copy of what GitHub doesn't have:",
                _ => "Shelf couldn't check GitHub, so the SSD may hold the only copy.",
            }));
            if (p.GitHub?.Level == Coverage.Partial) body.AddRange(p.GitHub.Gaps.Select(g => Sub(g)));
        }
        if (p.Linked.Count > 0)
        {
            body.Add(Point("\uE7BA", "Warn", "Git stops working in these linked folders until you bring the project back:"));
            body.AddRange(p.Linked.Select(l => Sub(l)));
        }
        body.AddRange(Used(p));
        return await Ask($"Move {p.Name} to the SSD?", body, "Move to SSD");
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => Row(sender).Cancel();

    // ---- GitHub -----------------------------------------------------------------------------------

    async void Backup_Click(object sender, RoutedEventArgs e)
    {
        var p = Row(sender);
        if (GitHub.Account == null && !await SignIn()) return;
        await Work(p, async ct =>
        {
            p.Show(0, "Working out what to upload…", waiting: true);
            var plan = await Task.Run(() => GitHub.Plan(p.Path, folders), ct);
            ct.ThrowIfCancellationRequested();
            if (plan.NothingToDo) { p.End(); ShowToast($"{p.Name} is already backed up."); await CheckGitHub([p]); return; }
            if (!await ConfirmBackup(p, plan)) return;
            p.Show(0, "Preparing the backup…", waiting: true);
            await Task.Run(() => GitHub.Backup(plan, new Progress<BackupProgress>(b => { if (!p.Idle && !ct.IsCancellationRequested) p.Show(b.Fraction, $"{b.Fraction * 100:0}%  ·  {b.Status}", waiting: b.Fraction >= 1); }), ct), ct);
            p.End();
            await CheckGitHub([p]);
            Remember();
            ShowToast($"{p.Name} is backed up to GitHub.");
        });
    }

    async Task<bool> ConfirmBackup(Project p, BackupPlan plan)
    {
        var what = new[] { plan.Files > 0 ? $"{GitHub.Count(plan.Files, "file")} ({GitHub.Bytes(plan.Bytes)})" : null, plan.Commits > 0 ? GitHub.Count(plan.Commits, "commit") : null }.OfType<string>();
        var body = new List<UIElement>
        {
            Paragraph($"{string.Join(" and ", what)} will be uploaded to {(plan.Repo == null ? "a new private project on your GitHub" : plan.Repo)}. Your own branches and unfinished work stay exactly as they are."),
        };
        if (plan.TooLarge)
        {
            body.Add(Point("\uE711", "Bad", "This is more than GitHub accepts in one upload (2 GB). Moving it to the SSD is the better choice."));
            await Ask($"{p.Name} is too big for GitHub", body, null, "Close");
            return false;
        }
        void Skipped(List<string> files, string text)
        {
            if (files.Count == 0) return;
            body.Add(Point("\uE7BA", "Warn", text));
            body.AddRange(files.Take(4).Select(f => Sub(f)));
            if (files.Count > 4) body.Add(Sub($"and {files.Count - 4:N0} more"));
        }
        Skipped(plan.Oversize, "Too big for GitHub (over 100 MB), so not included:");
        Skipped(plan.Secrets, "Look like passwords or keys, so not included:");
        Skipped(plan.Nested, "Separate git projects inside this one, so not included:");
        if (plan.IgnoredBytes >= 1_000_000) body.Add(Point("\uE7BA", "Warn", $"{GitHub.Bytes(plan.IgnoredBytes)} that this project tells git to skip isn't included."));
        if (plan.HistoryBlocked) body.Add(Point("\uE7BA", "Warn", "The history contains a file GitHub refuses. Today's files are backed up, the older history isn't."));
        Skipped(plan.SecretsInHistory, "Already part of this project's history, so these will be uploaded even though they look like passwords or keys:");

        CheckBox? agree = null;
        if (plan.IsPublic)
        {
            body.Add(Point("\uE711", "Bad", $"{plan.Repo} is not private. Others can see whatever you upload."));
            body.Add(agree = new CheckBox { Content = "I'm fine with that", Margin = new(0, 14, 0, 0) });
        }
        return await Ask($"Back up {p.Name}?", body, "Back up", needs: agree);
    }

    void GitHub_Click(object sender, RoutedEventArgs e)
    {
        var state = Row(sender).GitHub;
        if (state?.Url != null) Open(state.Url);
        else if (state?.Level == Coverage.None && Row(sender).Stored == null) Backup_Click(sender, e);
    }

    async void Account_Click(object sender, RoutedEventArgs e)
    {
        if (GitHub.Account != null) Open("https://github.com/" + (GitHub.Account == "GitHub" ? "" : GitHub.Account));
        else if (await SignIn()) await CheckGitHub(onPc.ToList());
    }

    void ShowAccount() => AccountText.Text = GitHub.Account ?? "Sign in to GitHub";

    async Task<bool> SignIn()
    {
        using var stop = new CancellationTokenSource();
        var code = new TextBlock { Text = "…", FontSize = 34, FontWeight = FontWeights.SemiBold, FontFamily = new("Cascadia Mono, Consolas"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 22, 0, 10) };
        var hint = Paragraph("Getting a code from GitHub…");
        var job = GitHub.SignIn(c => Dispatcher.Invoke(() =>
        {
            code.Text = c;
            hint.Text = "The code is copied. Your browser opens GitHub: paste it there and approve. This closes by itself.";
            try { Clipboard.SetText(c); } catch (COMException) { hint.Text = "Your browser opens GitHub: type this code there and approve. This closes by itself."; }
            Open("https://github.com/login/device");
        }), stop.Token);
        var sheet = Ask("Sign in to GitHub", [Paragraph("Once, so Shelf can store private backups in your account. You sign in on GitHub's own page; Shelf never sees your password."), code, hint], null, "Cancel");
        await Task.WhenAny(job, sheet);
        if (sheet.IsCompleted) stop.Cancel(); else { CloseSheet(false); await sheet; }
        try { await job; }
        catch (OperationCanceledException) { return false; }
        catch (ShelfException e) { await Tell("Not signed in", e.Message); return false; }
        ShowAccount();
        ShowToast($"Signed in as {GitHub.Account}.");
        return true;
    }

    static void Open(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    // ---- Toolbar ----------------------------------------------------------------------------------

    void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (Space == null) return; // still loading the window
        bool space = SpaceTab.IsChecked == true;
        ProjectsPage.Visibility = space ? Visibility.Collapsed : Visibility.Visible;
        SpacePage.Visibility = space ? Visibility.Visible : Visibility.Collapsed;
        if (space) Space.ShowDrives(storage);
    }

    async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (Space.IsVisible) { Space.Measure(); return; }
        if (Working) ShowToast("Shelf can search again when the current job is done.", good: false);
        else await Refresh();
    }

    async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder that has projects inside it" };
        if (dialog.ShowDialog(this) != true) return;
        string folder = System.IO.Path.TrimEndingDirectorySeparator(dialog.FolderName);
        if (settings.Places.Contains(folder, StringComparer.OrdinalIgnoreCase)) { ShowToast("Shelf already looks there.", good: false); return; }
        if (System.IO.Path.GetPathRoot(folder) == folder || folder.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)
            || folder.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase))
        { await Tell("That folder belongs to Windows", "Moving things out of it could break your PC. Choose a folder with your own projects."); return; }
        settings.Places.Add(folder);
        settings.Save();
        if (Working) ShowToast("Added. It shows up at the next search."); else await Refresh();
    }

    // ---- Sheet and toast --------------------------------------------------------------------------

    TaskCompletionSource<bool>? answer;
    readonly SemaphoreSlim oneSheet = new(1);

    async Task<bool> Ask(string title, IEnumerable<UIElement> body, string? yes, string no = "Cancel", CheckBox? needs = null)
    {
        await oneSheet.WaitAsync();
        try
        {
            answer = new();
            var before = Keyboard.FocusedElement;
            SheetTitle.Text = title;
            SheetBody.Children.Clear();
            foreach (var e in body) SheetBody.Children.Add(e);
            SheetNo.Content = no;
            SheetYes.Content = yes;
            SheetYes.Visibility = yes == null ? Visibility.Collapsed : Visibility.Visible;
            SheetYes.IsEnabled = needs == null;
            if (needs != null) needs.Click += (_, _) => SheetYes.IsEnabled = needs.IsChecked == true;
            Page.IsEnabled = false;
            Sheet.Visibility = Visibility.Visible;
            Sheet.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(Motion.On ? 160 : 0)));
            Motion.Enter(SheetCard, 18);
            (yes == null || needs != null ? SheetNo : SheetYes).Focus();
            bool result = await answer.Task;
            await Motion.Leave(Sheet, 130);
            Sheet.Visibility = Visibility.Collapsed;
            Page.IsEnabled = true;
            before?.Focus();
            return result;
        }
        finally { oneSheet.Release(); }
    }

    void CloseSheet(bool result) => answer?.TrySetResult(result);
    void SheetYes_Click(object sender, RoutedEventArgs e) => CloseSheet(true);
    void SheetNo_Click(object sender, RoutedEventArgs e) => CloseSheet(false);
    void Sheet_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) CloseSheet(false); }

    Task Tell(string title, string text, IEnumerable<string>? lines = null) => Ask(title, [Paragraph(text), .. (lines ?? []).Select(l => Sub(l, 0))], null, "OK");

    static TextBlock Paragraph(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 22, Foreground = Brush("Muted") };
    static TextBlock Sub(string text, double indent = 27) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(indent, 5, 0, 0), FontSize = 13, Foreground = Brush("Muted") };
    static DockPanel Point(string icon, string color, string text) => new()
    {
        Margin = new(0, 16, 0, 0),
        Children =
        {
            new TextBlock { Style = (Style)Application.Current.FindResource("Icon"), Text = icon, Foreground = Brush(color), VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 3, 12, 0) },
            new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 21 },
        },
    };

    void ShowToast(string text, bool good = true)
    {
        ToastText.Text = text;
        ToastIcon.Text = good ? "\uE73E" : "\uE946";
        ToastIcon.Foreground = Brush(good ? "Good" : "Muted");
        Toast.Visibility = Visibility.Visible;
        Motion.Enter(Toast, 24);
        toastTimer.Stop();
        toastTimer.Start();
    }

    // ---- Window -----------------------------------------------------------------------------------

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        int dark = 1, caption = 0x0014120F; // the page colour, as BGR, so the title bar blends in
        DwmSetWindowAttribute(handle, 20, ref dark, 4);
        DwmSetWindowAttribute(handle, 35, ref caption, 4);
        HwndSource.FromHwnd(handle).AddHook((nint _, int message, nint _, nint _, ref bool _) =>
        {
            if (message == 0x0219) { driveChange.Stop(); driveChange.Start(); } // a drive was plugged in or removed
            return 0;
        });
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (closing || !Working) { leaving.Cancel(); Space.Stop(); return; }
        e.Cancel = true;
        if (askingToClose) return;
        askingToClose = true;
        CloseSheet(false); // another question may be open; closing goes first
        bool stop = await Ask("Stop and close?", [Paragraph("Shelf is still working. If you close now it stops safely, and the project it's moving stays where it was.")], "Stop and close", "Keep going");
        askingToClose = false;
        if (!stop) return;
        foreach (var p in onPc.Concat(onSsd).Concat(jobs).Where(p => !p.Idle).ToList()) p.Cancel();
        while (Working) await Task.Delay(100);
        closing = true;
        Close();
    }

    [LibraryImport("dwmapi")] private static partial int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    [LibraryImport("kernel32")] private static partial uint SetThreadExecutionState(uint flags);
}
