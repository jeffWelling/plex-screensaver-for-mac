using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Montage.Core.Models;
using Montage.Core.Playback;
using Montage.Windows.Platform;

namespace Montage.Windows.Rendering;

public sealed class MontageSurfaceView : Grid, IMontageSurface
{
    private readonly IAccessibilityState _accessibility;
    private readonly GridPanel _grid = new();
    private readonly List<GridCellView> _cells = [];

    internal Border? Cover { get; private set; }
    internal Border? Status { get; private set; }
    internal Border? Hud { get; private set; }
    internal IReadOnlyList<GridCellView> Cells => _cells;

    public MontageSurfaceView(IAccessibilityState accessibility)
    {
        _accessibility = accessibility;
        Background = Brushes.Black;
        ClipToBounds = true;
        Children.Add(_grid);
        Loaded += (_, _) =>
        {
            _accessibility.Changed -= UpdateAccessibilityAppearance;
            _accessibility.Changed += UpdateAccessibilityAppearance;
            UpdateAccessibilityAppearance();
        };
        Unloaded += (_, _) => _accessibility.Changed -= UpdateAccessibilityAppearance;
        SizeChanged += (_, _) =>
        {
            LayoutStatus();
            Resized?.Invoke();
        };
    }

    public event Action? Resized;
    public event Action? ScaleChanged;

    double IMontageSurface.Width => ActualWidth;
    double IMontageSurface.Height => ActualHeight;
    public double Scale => VisualTreeHelper.GetDpi(this).DpiScaleX;
    public bool ReduceMotion => _accessibility.ReduceMotion;

    public IReadOnlyList<IGridCellView> BuildGrid(int rows, int columns, ArtworkFraming framing)
    {
        RemoveGrid();
        _grid.Rows = Math.Max(1, rows);
        _grid.Columns = Math.Max(1, columns);
        for (var i = 0; i < _grid.Rows * _grid.Columns; i++)
        {
            var cell = new GridCellView(framing, _accessibility);
            _cells.Add(cell);
            _grid.Children.Add(cell);
        }
        return _cells.ToArray();
    }

    public void RemoveGrid()
    {
        // Cells leaving the tree stop animating, so settle them to deliver owed completions.
        foreach (var cell in _cells) cell.FinishTransition();
        _cells.Clear();
        _grid.Children.Clear();
    }

    public void ShowCover()
    {
        RemoveCover();
        Cover = new Border { Background = Brushes.Black };
        Add(Cover, 1);
    }

    public void RevealCover(TimeSpan duration)
    {
        if (Cover is not { } cover) return;
        if (duration <= TimeSpan.Zero) { RemoveCover(); return; }
        GridCellView.Fade(cover, 0, duration, (_, _) =>
        {
            Children.Remove(cover);
            if (Cover == cover) Cover = null;
        });
    }

    public void RemoveCover()
    {
        if (Cover is not null) Children.Remove(Cover);
        Cover = null;
    }

    public void ShowStatus(string text, bool compact)
    {
        RemoveStatus();
        Status = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(217, 0, 0, 0)), // 85%
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Height = compact ? 36 : 88,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = compact ? VerticalAlignment.Bottom : VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, compact ? 24 : 0),
            Child = new TextBlock
            {
                Text = text,
                Foreground = Brushes.White,
                FontSize = compact ? 14 : 18,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            },
        };
        LayoutStatus();
        Add(Status, 3); // above the debug overlay, which it overlaps when compact
    }

    public void RemoveStatus()
    {
        if (Status is not null) Children.Remove(Status);
        Status = null;
    }

    public void ShowHud(string text)
    {
        if (Hud is null)
        {
            Hud = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(204, 0, 0, 0)), // 80%
                Width = 420,
                Height = 50,
                Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Child = new TextBlock
                {
                    Foreground = Brushes.White,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11,
                },
            };
            Add(Hud, 2);
        }
        ((TextBlock)Hud.Child).Text = text;
    }

    public void RemoveHud()
    {
        if (Hud is not null) Children.Remove(Hud);
        Hud = null;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _grid.InvalidateArrange();
        ScaleChanged?.Invoke();
    }

    private void Add(UIElement element, int order)
    {
        SetZIndex(element, order);
        Children.Add(element);
    }

    private void LayoutStatus()
    {
        if (Status is not null) Status.Width = Math.Max(0, Math.Min(520, ActualWidth - 32));
    }

    private void UpdateAccessibilityAppearance()
    {
        foreach (var cell in _cells) cell.UpdateAccessibilityAppearance();
    }
}
