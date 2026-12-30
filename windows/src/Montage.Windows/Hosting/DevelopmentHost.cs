using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Montage.Windows.Platform;

namespace Montage.Windows.Hosting;

/// <summary>Sample-mode switches, read by the session factory each time a session is made.</summary>
public sealed class DevelopmentOptions
{
    public bool UseInstalledSettings { get; init; }
    public bool SimulateOffline { get; set; }
    /// <summary>Seconds, 0 to 3.</summary>
    public double SimulatedLatency { get; set; }
}

/// <summary>The /w window, the counterpart of the Mac development app.</summary>
internal sealed class DevelopmentHost
{
    private readonly Window _window;
    private readonly PlaybackPane _pane;

    public DevelopmentHost(DevelopmentOptions options, PlaybackSessionFactory factory, IAccessibilityState accessibility,
        PowerMonitor power, Action<nint> showOptions, Action exit)
    {
        _pane = new PlaybackPane(factory, accessibility, power, isPreview: false);
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8) };
        if (!options.UseInstalledSettings)
        {
            var offline = new CheckBox { Content = "Offline", IsChecked = options.SimulateOffline, VerticalAlignment = VerticalAlignment.Center };
            offline.Click += (_, _) =>
            {
                options.SimulateOffline = offline.IsChecked == true;
                _pane.Restart();
            };
            var delay = new ComboBox { Width = 140, Margin = new Thickness(12, 0, 0, 0) };
            AutomationProperties.SetName(delay, "Connection delay");
            foreach (var seconds in new[] { 0.0, 0.5, 1.0, 3.0 })
                delay.Items.Add(new ComboBoxItem
                {
                    Content = seconds == 0 ? "No delay" : string.Create(CultureInfo.InvariantCulture, $"{seconds:0.0} seconds"),
                    Tag = seconds,
                    IsSelected = seconds == options.SimulatedLatency,
                });
            delay.SelectionChanged += (_, _) =>
            {
                if (delay.SelectedItem is not ComboBoxItem { Tag: double seconds }) return;
                options.SimulatedLatency = seconds;
                _pane.Restart();
            };
            bar.Children.Add(offline);
            bar.Children.Add(delay);
            bar.Children.Add(new Label { Content = "Connection delay", Target = delay });
        }
        var restart = new Button { Content = "Restart", Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(12, 2, 12, 2) };
        restart.Click += (_, _) => _pane.Restart();
        var configure = new Button { Content = "Options", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 2, 12, 2) };
        bar.Children.Add(restart);
        bar.Children.Add(configure);

        var layout = new DockPanel { UseLayoutRounding = true };
        DockPanel.SetDock(bar, Dock.Top);
        layout.Children.Add(bar);
        layout.Children.Add(_pane.Surface);
        _window = new Window { Title = "Montage Development", Width = 1280, Height = 720, Content = layout };
        configure.Click += (_, _) => showOptions(new System.Windows.Interop.WindowInteropHelper(_window).Handle);
        _window.Closed += (_, _) =>
        {
            _pane.Dispose();
            exit();
        };
    }

    public void Start()
    {
        _window.Show();
        _pane.Start();
    }
}
