using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Shelf;

/// <summary>
/// The one bar used everywhere: drive space, project size and progress. All parts are fractions of the full width and glide to new values.
/// Ghost previews a change: positive is space about to be filled, negative is space about to be freed.
/// </summary>
public class Bar : FrameworkElement
{
    static DependencyProperty Shown(string name) => DependencyProperty.Register(name, typeof(double), typeof(Bar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    static DependencyProperty Target(string name, DependencyProperty shown) => DependencyProperty.Register(name, typeof(double), typeof(Bar), new PropertyMetadata(0.0, (d, e) => Glide((Bar)d, shown, (double)e.NewValue)));

    static readonly DependencyProperty ShownBase = Shown("ShownBase"), ShownValue = Shown("ShownValue"), ShownGhost = Shown("ShownGhost");
    public static readonly DependencyProperty BaseProperty = Target(nameof(Base), ShownBase), ValueProperty = Target(nameof(Value), ShownValue), GhostProperty = Target(nameof(Ghost), ShownGhost);
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(Bar), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BusyProperty = DependencyProperty.Register(nameof(Busy), typeof(bool), typeof(Bar), new PropertyMetadata(false, (d, e) => ((Bar)d).Pulse((bool)e.NewValue)));

    /// <summary>The grey part, e.g. everything on the drive that isn't a project.</summary>
    public double Base { get => (double)GetValue(BaseProperty); set => SetValue(BaseProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Ghost { get => (double)GetValue(GhostProperty); set => SetValue(GhostProperty, value); }
    public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    /// <summary>Breathes while the end isn't known yet.</summary>
    public bool Busy { get => (bool)GetValue(BusyProperty); set => SetValue(BusyProperty, value); }

    static void Glide(Bar bar, DependencyProperty property, double to) =>
        bar.BeginAnimation(property, new DoubleAnimation(to, TimeSpan.FromMilliseconds(Motion.On ? 350 : 0)) { EasingFunction = Motion.Ease });

    void Pulse(bool on) => BeginAnimation(OpacityProperty, on && Motion.On
        ? new DoubleAnimation(1, 0.35, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } }
        : null);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, r = h / 2;
        if (w <= 0) return;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), r, r));
        dc.DrawRectangle((Brush)FindResource("Track"), null, new Rect(0, 0, w, h));

        double grey = (double)GetValue(ShownBase) * w, value = (double)GetValue(ShownValue) * w, ghost = (double)GetValue(ShownGhost) * w;
        double end = Math.Clamp(grey + value, 0, w);
        if (grey > 0) dc.DrawRectangle((Brush)FindResource("Other"), null, new Rect(0, 0, Math.Min(grey, w), h));
        if (value > 0) Part(grey, end, 1);
        if (ghost > 0) Part(end, Math.Min(w, end + Math.Max(ghost, 3)), 0.45);
        if (ghost < 0)
        {
            double from = Math.Max(0, end + Math.Min(ghost, -3));
            dc.DrawRectangle((Brush)FindResource("Track"), null, new Rect(from, 0, end - from, h));
            Part(from, end, 0.45);
        }
        dc.Pop();

        void Part(double from, double to, double opacity)
        {
            double gap = from > 0 ? 2 : 0;
            if (to - from - gap <= 0) return;
            dc.PushOpacity(opacity);
            dc.DrawRectangle(Fill, null, new Rect(from + gap, 0, to - from - gap, h));
            dc.Pop();
        }
    }
}

public static class Motion
{
    /// <summary>Follows the Windows setting "Animation effects".</summary>
    public static bool On => SystemParameters.ClientAreaAnimation;
    public static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

    public static void Enter(FrameworkElement e, double rise = 10, int delay = 0)
    {
        if (!On) { e.Opacity = 1; return; }
        var move = new TranslateTransform(0, rise);
        e.RenderTransform = move;
        var wait = TimeSpan.FromMilliseconds(delay);
        e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { BeginTime = wait, EasingFunction = Ease });
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(rise, 0, TimeSpan.FromMilliseconds(320)) { BeginTime = wait, EasingFunction = Ease });
    }

    public static async Task Leave(FrameworkElement e, int ms = 160)
    {
        if (!On) return;
        e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(ms)));
        await Task.Delay(ms);
    }
}
