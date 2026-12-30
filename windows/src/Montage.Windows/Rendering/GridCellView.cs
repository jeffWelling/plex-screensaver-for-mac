using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Playback;
using Montage.Windows.Imaging;
using Montage.Windows.Platform;

namespace Montage.Windows.Rendering;

/// <summary>A cell holds its bitmaps only while artwork is visible or crossfading.</summary>
public sealed class GridCellView : Grid, IGridCellView
{
    // Narrower than this, as in the Screen Saver Settings thumbnail, a title is only a blob and a dot.
    private const double MinimumTitleWidth = 60;

    private readonly IAccessibilityState _accessibility;
    private readonly Stretch _stretch;
    private int _generation;
    private bool _firstIsActive = true;
    private bool _hasImage;
    private TimeSpan? _maximumAnimation;
    private Transition? _pending;

    internal Border First { get; } = new() { Opacity = 0 };
    internal Border Second { get; } = new() { Opacity = 0 };
    internal TextBlock TitleText { get; } = new()
    {
        FontFamily = new FontFamily("Segoe UI"),
        FontWeight = FontWeights.Medium,
        Foreground = Brushes.White,
        TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
    internal Border TitlePill { get; }
    internal Border Active => _firstIsActive ? First : Second;
    internal Border Inactive => _firstIsActive ? Second : First;

    public GridCellView(ArtworkFraming framing, IAccessibilityState accessibility)
    {
        _accessibility = accessibility;
        _stretch = framing == ArtworkFraming.Fit ? Stretch.Uniform : Stretch.UniformToFill;
        Background = Brushes.Black;
        ClipToBounds = true;
        TitlePill = new Border
        {
            Child = TitleText,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(10, 0, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Opacity = 0,
        };
        Children.Add(First);
        Children.Add(Second);
        Children.Add(TitlePill);
        SizeChanged += (_, _) => LayoutTitle();
        LayoutTitle();
        UpdateAccessibilityAppearance();
    }

    public void ShowTitle(string title, TimeSpan fade)
    {
        if (ActualWidth - 36 < MinimumTitleWidth) return;
        TitleText.Text = title;
        LayoutTitle();
        Fade(TitlePill, 1, Effective(fade));
    }

    public bool DisplayImage(IArtworkImage image, TimeSpan transition, Action? completion)
    {
        if (image is not WpfArtworkImage artwork) return false;
        Interrupt();
        var generation = ++_generation;
        var incoming = Inactive;
        var outgoing = Active;
        Fade(TitlePill, 0, TimeSpan.Zero);
        var brush = new ImageBrush(artwork.Source) { Stretch = _stretch };
        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
        RenderOptions.SetBitmapScalingMode(incoming, BitmapScalingMode.HighQuality);
        incoming.Background = brush;

        var duration = _hasImage ? Effective(transition) : TimeSpan.Zero;
        _firstIsActive = !_firstIsActive;
        _hasImage = true;
        if (duration == TimeSpan.Zero)
        {
            Fade(outgoing, 0, duration);
            Fade(incoming, 1, duration);
            outgoing.Background = null;
            completion?.Invoke();
            return true;
        }
        var pending = new Transition(generation, outgoing, completion);
        _pending = pending;
        Fade(outgoing, 0, duration);
        Fade(incoming, 1, duration, (_, _) => Complete(pending));
        return true;
    }

    public void FinishTransition()
    {
        Interrupt();
        _generation++;
        Fade(Active, _hasImage ? 1 : 0, TimeSpan.Zero);
        Fade(Inactive, 0, TimeSpan.Zero);
        Inactive.Background = null;
        Fade(TitlePill, 0, TimeSpan.Zero);
    }

    public void Clear()
    {
        Interrupt();
        _generation++;
        foreach (var layer in new[] { First, Second })
        {
            Fade(layer, 0, TimeSpan.Zero);
            layer.Background = null;
        }
        Fade(TitlePill, 0, TimeSpan.Zero);
        TitleText.Text = "";
        _hasImage = false;
    }

    public void UpdateRuntimePolicy(PlaybackRuntimePolicy policy) => _maximumAnimation = policy.MaximumTransitionDuration;

    internal void UpdateAccessibilityAppearance()
    {
        var opaque = _accessibility.ReduceTransparency || _accessibility.HighContrast;
        TitlePill.Background = new SolidColorBrush(Color.FromArgb(opaque ? (byte)255 : (byte)184, 0, 0, 0)); // 72%
    }

    internal TimeSpan Effective(TimeSpan proposed)
    {
        var duration = proposed > TimeSpan.Zero ? proposed : TimeSpan.Zero;
        var reduced = TimeSpan.FromSeconds(0.2);
        if (_accessibility.ReduceMotion && duration > reduced) duration = reduced;
        return _maximumAnimation is { } maximum && duration > maximum ? maximum : duration;
    }

    internal static double TitleFontSize(double cellHeight) => Math.Max(11, Math.Min(cellHeight / 12, 18));

    private void LayoutTitle()
    {
        var size = TitleFontSize(ActualHeight);
        TitleText.FontSize = size;
        TitleText.MaxWidth = Math.Max(0, ActualWidth - 36);
        TitlePill.Height = Math.Ceiling(size * 1.3) + 8;
    }

    /// <summary>The base value is the destination, so removing an animation leaves the element there.</summary>
    internal static void Fade(UIElement element, double opacity, TimeSpan duration, EventHandler? completed = null)
    {
        var from = element.Opacity;
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = opacity;
        if (duration <= TimeSpan.Zero) return;
        var animation = new DoubleAnimation(from, opacity, duration) { FillBehavior = FillBehavior.Stop };
        if (completed is not null) animation.Completed += completed;
        element.BeginAnimation(OpacityProperty, animation);
    }

    /// <summary>
    /// A removed animation raises nothing, but its completion is still owed. It is posted, never
    /// run inside the call that interrupted it.
    /// </summary>
    private void Interrupt()
    {
        if (_pending is not { } pending) return;
        _pending = null;
        Dispatcher.BeginInvoke(() => Complete(pending));
    }

    private void Complete(Transition transition)
    {
        if (transition.Done) return;
        transition.Done = true;
        if (_pending == transition) _pending = null;
        if (_generation == transition.Generation) transition.Outgoing.Background = null;
        transition.Completion?.Invoke();
    }

    private sealed class Transition(int generation, Border outgoing, Action? completion)
    {
        public int Generation => generation;
        public Border Outgoing => outgoing;
        public Action? Completion => completion;
        public bool Done { get; set; }
    }
}
