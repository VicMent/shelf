using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Shelf;

/// <summary>Draws a folder as tiles: the bigger the tile, the more space it takes. Two levels deep.</summary>
public class Treemap : FrameworkElement
{
    const double Header = 24;
    readonly List<(Rect Area, Node Node)> tiles = []; // outer tiles come before the ones inside them
    Node? folder;
    Brush place = Brushes.White;

    public event Action<Node>? Picked;
    /// <summary>The tile under the mouse, or null.</summary>
    public event Action<Node?, Rect>? Pointed;

    public void Show(Node? folder, Brush place) { (this.folder, this.place) = (folder, place); InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        tiles.Clear();
        var all = new Rect(RenderSize);
        dc.DrawRectangle(Brushes.Transparent, null, all); // so the mouse is noticed everywhere
        if (folder == null) return;
        foreach (var (area, node) in Layout(folder, all))
        {
            tiles.Add((area, node));
            if (node.Children.Count == 0 || area.Width < 70 || area.Height < Header + 26) { Leaf(dc, area, node); continue; }
            Fill(dc, area, (Brush)FindResource("SurfaceHi"), 1);
            Label(dc, new(area.X + 9, area.Y, area.Width - 14, Header + 2), $"{node.Name}  ·  {GitHub.Bytes(node.Size)}", "Text", 12.5);
            var inside = new Rect(area.X + 4, area.Y + Header, Math.Max(0, area.Width - 6), Math.Max(0, area.Height - Header - 2));
            foreach (var (a, n) in Layout(node, inside)) { tiles.Add((a, n)); Leaf(dc, a, n); }
        }
    }

    void Leaf(DrawingContext dc, Rect area, Node node)
    {
        Fill(dc, area, place, node.IsFile ? 0.2 : 0.36);
        if (area.Width > 52 && area.Height > 24) Label(dc, new(area.X + 8, area.Y + 2, area.Width - 14, Math.Min(area.Height, 24)), node.Name, "Text", 12);
        if (area.Width > 64 && area.Height > 48) Label(dc, new(area.X + 8, area.Y + 20, area.Width - 14, 22), GitHub.Bytes(node.Size), "Text", 11.5, 0.7);
    }

    static void Fill(DrawingContext dc, Rect r, Brush brush, double opacity)
    {
        if (r.Width <= 2 || r.Height <= 2) return;
        double round = Math.Min(r.Width, r.Height) > 16 ? 4 : 0;
        dc.PushOpacity(opacity);
        dc.DrawRoundedRectangle(brush, null, new(r.X, r.Y, r.Width - 2, r.Height - 2), round, round); // the gap keeps neighbours apart
        dc.Pop();
    }

    void Label(DrawingContext dc, Rect area, string words, string brush, double size, double opacity = 1)
    {
        var text = new FormattedText(words, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Variable Text, Segoe UI"), size, (Brush)FindResource(brush), VisualTreeHelper.GetDpi(this).PixelsPerDip)
        { MaxTextWidth = Math.Max(1, area.Width), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
        dc.PushOpacity(opacity);
        dc.DrawText(text, new(area.X, area.Y + (area.Height - text.Height) / 2));
        dc.Pop();
    }

    /// <summary>
    /// Fills the area in strips, each as close to square as possible ("squarified treemap"). What is too small to see is left empty,
    /// so the tiles that are drawn keep their true proportions.
    /// </summary>
    static IEnumerable<(Rect, Node)> Layout(Node folder, Rect r)
    {
        var items = folder.Children;
        double scale = r.Width * r.Height / Math.Max(1, Math.Max(folder.Size, items.Sum(i => i.Size)));
        for (int i = 0; i < items.Count && r.Width >= 3 && r.Height >= 3 && items[i].Size * scale >= 12;)
        {
            double side = Math.Min(r.Width, r.Height), biggest = items[i].Size * scale, sum = 0, worst = double.MaxValue;
            int end = i;
            for (; end < items.Count && items[end].Size > 0; end++)
            {
                double a = items[end].Size * scale, s = sum + a, shape = Math.Max(side * side * biggest / (s * s), s * s / (side * side * a));
                if (shape > worst) break;
                (worst, sum) = (shape, s);
            }
            double thick = sum / side, at = 0;
            bool upright = r.Width >= r.Height;
            for (; i < end; i++)
            {
                double length = items[i].Size * scale / thick;
                yield return (upright ? new(r.X, r.Y + at, thick, length) : new(r.X + at, r.Y, length, thick), items[i]);
                at += length;
            }
            r = upright ? new(r.X + thick, r.Y, Math.Max(0, r.Width - thick), r.Height) : new(r.X, r.Y + thick, r.Width, Math.Max(0, r.Height - thick));
        }
    }

    (Rect Area, Node Node) At(Point p) => tiles.LastOrDefault(t => t.Area.Contains(p));

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var (area, node) = At(e.GetPosition(this));
        Cursor = node == null ? null : Cursors.Hand;
        Pointed?.Invoke(node, area);
    }
    protected override void OnMouseLeave(MouseEventArgs e) => Pointed?.Invoke(null, default);
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { if (At(e.GetPosition(this)).Node is { } node) Picked?.Invoke(node); }
}
