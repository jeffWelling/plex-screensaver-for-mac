using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Montage.Core.Models;
using Montage.Core.Options;
using Montage.Core.Plex;
using Montage.Core.Settings;
using Montage.Windows.Hosting;
using Montage.Windows.Interop;
using Montage.Windows.Platform;
using Montage.Windows.Rendering;

namespace Montage.Windows.Options;

public delegate IPlaybackSession ArtworkPreviewFactory(MontageSurfaceView surface, SaverSettings settings,
    ConnectionSnapshot connection);

/// <summary>
/// The Options window. Every control is refreshed from the view model after any change, and writes
/// to it only for the user's own edits.
/// </summary>
public sealed class OptionsWindow : Window
{
    internal const double TwoColumnWidth = 820;
    private static readonly FontFamily HeadingFont = new("Bahnschrift");

    private readonly OptionsViewModel _model;
    private readonly IOptionsPlatform _platform;
    private readonly List<Action> _updates = [];
    private readonly ArtworkPreviewController? _preview;
    private bool _refreshing;
    private bool _refreshPending;

    private readonly Grid _root = new();
    private readonly Grid _stage = new() { ClipToBounds = true };
    private readonly GridDiagram _diagram = new();
    private readonly DisplayFrame _previewFrame = new();
    private readonly Grid _columns = new() { Margin = new Thickness(24, 8, 24, 0) };
    private readonly StackPanel _left = new();
    private readonly StackPanel _right = new();
    private TextBlock? _previewHint;

    public OptionsWindow(OptionsViewModel model, IOptionsPlatform platform, IAccessibilityState accessibility,
        MontageEnvironment environment, ArtworkPreviewFactory? createPreview, nint owner = 0)
    {
        _model = model;
        _platform = platform;
        if (createPreview is not null)
        {
            var log = new MontageLog(environment.DataDirectory);
            void Failed(Exception error)
            {
                log.Failure("preview.failed", error);
                _model.PreviewFailed();
            }
            _preview = new ArtworkPreviewController((settings, connection) => new PreviewSession(_previewFrame,
                new MontageSurfaceView(accessibility), surface => createPreview(surface, settings, connection),
                Failed), Failed);
        }

        Title = "Montage Options";
#pragma warning disable WPF0001 // the Fluent theme is experimental
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        UseLayoutRounding = true;
        var area = SystemParameters.WorkArea;
        Width = Math.Min(1000, area.Width);
        Height = Math.Min(820, area.Height);
        MinWidth = Math.Min(640, area.Width);
        MinHeight = Math.Min(560, area.Height);
        if (owner != 0 && NativeMethods.IsWindow(owner))
        {
            new WindowInteropHelper(this).Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;

        Build(environment);
        Content = _root;
        _root.SizeChanged += (_, _) => Arrange(_root.ActualWidth, _root.ActualHeight);
        _model.PropertyChanged += OnModelChanged;
        Loaded += (_, _) => _model.RefreshDiagnostics();
        Refresh();
    }

    internal Grid Root => _root;
    internal Grid Stage => _stage;
    internal GridDiagram Diagram => _diagram;
    internal bool SingleColumn => Grid.GetRow(_right) == 1;
    internal double StageHeight => _root.RowDefinitions[0].Height.Value;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(OnMessage);
    }

    // The stage has the primary display's shape, which no model change announces.
    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == NativeMethods.WmDisplayChange) QueueRefresh();
        return 0;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_model.IsApplying) e.Cancel = true;
        if (e.Cancel) return;
        // The title bar's close button is Cancel.
        _model.CancelPendingOperations();
        _model.CloseArtworkPreview();
    }

    protected override void OnClosed(EventArgs e)
    {
        _model.PropertyChanged -= OnModelChanged;
        _preview?.Stop();
        _model.Dispose();
        base.OnClosed(e);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e) => QueueRefresh();

    private void QueueRefresh()
    {
        if (_refreshPending) return;
        _refreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, Refresh);
    }

    internal void Refresh()
    {
        _refreshPending = false;
        _refreshing = true;
        try
        {
            foreach (var update in _updates) update();
        }
        finally { _refreshing = false; }
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (_preview is null) return;
        if (!_model.IsPreviewing) _preview.Stop();
        else if (_preview.Session is null) _preview.Mount(_model.DraftSettings, _model.CurrentConnection);
        else _preview.Update(_model.DraftSettings, _model.CurrentConnection);
    }

    /// <summary>Runs a user's edit, then shows its result.</summary>
    private void Edit(Action change)
    {
        if (_refreshing) return;
        change();
        QueueRefresh();
    }

    // ===== Layout =====

    private void Build(MontageEnvironment environment)
    {
        _root.SetResourceReference(Panel.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        foreach (var height in new[] { new GridLength(328), GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            _root.RowDefinitions.Add(new RowDefinition { Height = height });

        var screen = new Border { Background = Brushes.Black, Child = _stage };
        _stage.Children.Add(_diagram);
        _stage.Children.Add(_previewFrame);
        _updates.Add(() =>
        {
            var displays = _platform.Displays;
            var display = GridDiagram.StageDisplay(displays.Count > 0 ? displays[0] : null);
            _previewFrame.Display = display;
            _diagram.Show(_model.DraftSettings, display);
            _diagram.Visibility = Visible(!_model.IsPreviewing || _preview is null);
        });
        Add(_root, screen, 0);

        var styles = StyleRow();
        Add(_root, styles, 1);

        _columns.ColumnDefinitions.Add(new ColumnDefinition());
        _columns.ColumnDefinitions.Add(new ColumnDefinition());
        _columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _columns.Children.Add(_left);
        _columns.Children.Add(_right);
        Arrange(1000, 820);
        _left.Children.Add(SourceSection());
        _left.Children.Add(LibrariesSection());
        _left.Children.Add(FiltersSection());
        _right.Children.Add(DisplaySection());
        _right.Children.Add(OfflineSection());
        Add(_root, new ScrollViewer
        {
            Content = _columns,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false,
        }, 2);
        Add(_root, Footer(environment), 3);

        _updates.Add(() => styles.IsEnabled = _columns.IsEnabled = !_model.IsApplying);
    }

    private void Arrange(double width, double height)
    {
        _root.RowDefinitions[0].Height = new GridLength(Math.Max(200, Math.Round(height * 0.4)));
        var single = width < TwoColumnWidth;
        Grid.SetColumnSpan(_left, single ? 2 : 1);
        Grid.SetColumn(_right, single ? 0 : 1);
        Grid.SetColumnSpan(_right, single ? 2 : 1);
        Grid.SetRow(_right, single ? 1 : 0);
        _left.Margin = new Thickness(0, 0, single ? 0 : 16, 0);
        _right.Margin = new Thickness(single ? 0 : 16, 0, 0, 0);
        if (_previewHint is not null) _previewHint.Visibility = Visible(!single);
    }

    private FrameworkElement StyleRow()
    {
        var row = new Grid { Margin = new Thickness(24, 12, 24, 4) };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });

        var presets = new StackPanel { Orientation = Orientation.Horizontal };
        presets.Children.Add(new TextBlock
        {
            Text = "Start with a style",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        });
        foreach (var (preset, label) in new[]
        {
            (PresentationPreset.Mosaic, "_Mosaic"), (PresentationPreset.PosterWall, "Poster _Wall"),
            (PresentationPreset.Calm, "Ca_lm"),
        })
        {
            // Not a ToggleButton: UI Automation toggles one without raising Click.
            var button = Button(label, () => _model.ApplyPreset(preset));
            button.Margin = new Thickness(0, 0, 8, 0);
            _updates.Add(() => ShowSelected(button, _model.ActivePreset == preset));
            presets.Children.Add(button);
        }
        row.Children.Add(presets);

        const string hint = "Preview your unsaved changes with real artwork.";
        _previewHint = Secondary(hint);
        _previewHint.VerticalAlignment = VerticalAlignment.Center;
        _previewHint.TextAlignment = TextAlignment.Right;
        _previewHint.Margin = new Thickness(8, 0, 12, 0);
        Grid.SetColumn(_previewHint, 1);
        row.Children.Add(_previewHint);

        var preview = Button("Show live _preview", _model.ShowArtworkPreview,
            () => _preview is not null && (_model.IsConnected || _model.IsPreviewing));
        preview.Margin = default;
        preview.ToolTip = hint;
        AutomationProperties.SetHelpText(preview, hint);
        _updates.Add(() => SetLabel(preview, _model.IsPreviewing ? "Hide _preview" : "Show live _preview"));
        Grid.SetColumn(preview, 2);
        row.Children.Add(preview);

        var failure = Status(() => _model.PreviewMessage);
        failure.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        failure.Margin = new Thickness(24, 0, 24, 4);
        failure.TextAlignment = TextAlignment.Right;
        var area = new StackPanel();
        area.Children.Add(row);
        area.Children.Add(failure);
        return area;
    }

    private FrameworkElement Footer(MontageEnvironment environment)
    {
        var footer = new DockPanel { Margin = new Thickness(24, 12, 24, 12), LastChildFill = false };
        var version = Secondary($"Montage {environment.Version} ({environment.Build})");
        version.VerticalAlignment = VerticalAlignment.Center;
        version.Margin = new Thickness(0, 0, 12, 0);
        var copy = Button("Cop_y diagnostics", _model.CopyDiagnostics, () => _model.DiagnosticSummary.Length > 0);
        copy.Margin = default;

        var apply = Button("_Apply and Close", () => _model.Apply(Close), () => !_model.IsApplying);
        apply.IsDefault = true;
        apply.Margin = new Thickness(8, 0, 0, 0);
        apply.SetResourceReference(StyleProperty, "AccentButtonStyle");
        var cancel = Button("_Cancel", () => _model.Cancel(Close), () => !_model.IsApplying);
        cancel.IsCancel = true;
        cancel.Margin = default;
        var saving = Status(() => _model.IsApplying ? "Saving…" : "");
        saving.VerticalAlignment = VerticalAlignment.Center;
        saving.Margin = new Thickness(0, 0, 12, 0);

        foreach (var (element, side) in new (FrameworkElement, Dock)[]
        {
            (version, Dock.Left), (copy, Dock.Left), (apply, Dock.Right), (cancel, Dock.Right), (saving, Dock.Right),
        })
        {
            DockPanel.SetDock(element, side);
            footer.Children.Add(element);
        }
        // Docked right to left, so the tab order is set to read left to right.
        KeyboardNavigation.SetTabIndex(copy, 0);
        KeyboardNavigation.SetTabIndex(cancel, 1);
        KeyboardNavigation.SetTabIndex(apply, 2);
        KeyboardNavigation.SetTabNavigation(footer, KeyboardNavigationMode.Local);

        var area = new StackPanel();
        var line = new Border { Height = 1 };
        line.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
        area.Children.Add(line);
        area.Children.Add(footer);
        return area;
    }

    // ===== Sections =====

    private FrameworkElement SourceSection()
    {
        var section = Section(out _, "Artwork source");
        section.Children.Add(Choice("Artwork from", Enum.GetValues<ProviderType>(), p => p.DisplayName(),
            () => _model.ProviderType, p => _model.ProviderType = p));
        section.Children.Add(PlexAccount());
        section.Children.Add(JellyfinAccount());
        section.Children.Add(LocalFolder());
        section.Children.Add(Busy("Reading saved credentials…", () => _model.IsRestoring));

        var warning = Status(() => _model.UsesHttp
            ? "Warning: this HTTP connection sends sign-in credentials and artwork without encryption. Use an HTTPS server address where available."
            : "");
        warning.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
        section.Children.Add(warning);

        var test = new DockPanel();
        var refresh = Button("_Test / Refresh", _model.TestConnection,
            () => !_model.IsTesting && _model.IsConnected && !_model.IsManagingCache);
        refresh.Margin = new Thickness(8, 0, 0, 0);
        refresh.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(refresh, Dock.Right);
        test.Children.Add(refresh);
        var result = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        result.Children.Add(Status(() => _model.TestMessage));
        result.Children.Add(Busy(null, () => _model.IsTesting));
        test.Children.Add(result);
        test.Margin = new Thickness(0, 4, 0, 4);
        section.Children.Add(test);

        var storage = Status(() => _model.StorageMessage);
        storage.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        section.Children.Add(storage);
        var retry = Button("Try a_gain", _model.RetryCredentials, () => !_model.IsRestoring,
            () => _model.StorageMessage.Length > 0 && _model.ProviderType != ProviderType.Local);
        section.Children.Add(retry);
        return section;
    }

    private FrameworkElement PlexAccount()
    {
        var panel = new StackPanel();
        _updates.Add(() => panel.Visibility = Visible(_model.ProviderType == ProviderType.Plex));

        var signedIn = new StackPanel();
        var address = new TextBox { IsReadOnly = true, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(address, "Plex server address");
        signedIn.Children.Add(address);
        signedIn.Children.Add(Row(Button("Change ser_ver", _model.ChangeServer),
            Button("Sign _out", _model.SignOut)));
        panel.Children.Add(signedIn);

        var servers = new StackPanel();
        panel.Children.Add(servers);
        IReadOnlyList<PlexServer>? shown = null;

        var signedOut = Row(
            Button("Sign _in with Plex", _model.SignInWithPlex, () => !_model.IsSigningIn),
            Button("Cancel sign-in", _model.CancelPendingOperations, visible: () => _model.IsSigningIn));
        panel.Children.Add(signedOut);
        panel.Children.Add(Busy(null, () => _model.IsSigningIn));

        _updates.Add(() =>
        {
            var choosing = !_model.IsSignedIn && _model.DiscoveredServers.Count > 0;
            signedIn.Visibility = Visible(_model.IsSignedIn);
            servers.Visibility = Visible(choosing);
            signedOut.Visibility = Visible(!_model.IsSignedIn && !choosing);
            if (address.Text != _model.PlexServerUrl) address.Text = _model.PlexServerUrl;
            if (ReferenceEquals(shown, _model.DiscoveredServers)) return;
            shown = _model.DiscoveredServers;
            ShowServers(servers, shown);
        });
        panel.Children.Add(Status(() => _model.SignInStatus));
        return panel;
    }

    private void ShowServers(StackPanel panel, IReadOnlyList<PlexServer> servers)
    {
        panel.Children.Clear();
        panel.Children.Add(Secondary("Secure LAN connections use Plex’s DNS names. If those names don’t resolve, choose Direct LAN (HTTP) to connect by IP without port forwarding. HTTP sends your Plex token and artwork without encryption."));
        foreach (var server in servers)
        {
            var name = new TextBlock { Text = server.Name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            name.Margin = new Thickness(0, 8, 0, 4);
            panel.Children.Add(name);
            if (server.Connections.Count == 0)
                panel.Children.Add(ServerButton(server, null, server.Uri, null));
            else
                foreach (var connection in server.Connections)
                    panel.Children.Add(ServerButton(server, connection,
                        OptionsViewModel.ConnectionLabel(connection), connection.Uri));
        }
    }

    private Button ServerButton(PlexServer server, PlexConnection? connection, string label, string? detail)
    {
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        if (detail is not null) text.Children.Add(new TextBlock { Text = detail, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        var button = new Button
        {
            Content = text,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 4),
        };
        AutomationProperties.SetName(button, $"{server.Name}, {label}" + (detail is null ? "" : $", {detail}"));
        button.Click += (_, _) => Edit(() => _model.SelectServer(server, connection));
        return button;
    }

    private FrameworkElement JellyfinAccount()
    {
        var panel = new StackPanel();
        _updates.Add(() => panel.Visibility = Visible(_model.ProviderType == ProviderType.Jellyfin));

        var connected = new StackPanel();
        connected.Children.Add(Status(() => $"{_model.JellyfinUsername} · {_model.JellyfinServerUrl}"));
        connected.Children.Add(Row(Button("D_isconnect", _model.DisconnectJellyfin)));
        panel.Children.Add(connected);

        var form = new StackPanel();
        var server = Field(form, "Ser_ver address", () => _model.JellyfinServerUrl, v => _model.JellyfinServerUrl = v);
        server.ToolTip = "An HTTPS Jellyfin address, including a server subpath if needed";
        AutomationProperties.SetHelpText(server, (string)server.ToolTip);
        Field(form, "_Username", () => _model.JellyfinUsername, v => _model.JellyfinUsername = v);

        var password = new PasswordBox { Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(password, "Password");
        password.PasswordChanged += (_, _) => Edit(() => _model.JellyfinPassword = password.Password);
        password.KeyDown += (_, e) =>
        {
            // Enter here signs in; it must not reach the default button and close the window.
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (CanConnectJellyfin()) Edit(_model.ConnectToJellyfin);
        };
        _updates.Add(() =>
        {
            if (_model.JellyfinPassword.Length == 0 && password.SecurePassword.Length > 0) password.Clear();
        });
        form.Children.Add(new Label { Content = "Passwor_d", Target = password, Padding = new Thickness(0, 0, 0, 2) });
        form.Children.Add(password);
        form.Children.Add(Row(
            Button("C_onnect", _model.ConnectToJellyfin, CanConnectJellyfin),
            Button("Cancel connection", _model.CancelPendingOperations, visible: () => _model.IsJellyfinConnecting)));
        form.Children.Add(Busy(null, () => _model.IsJellyfinConnecting));
        panel.Children.Add(form);

        _updates.Add(() =>
        {
            connected.Visibility = Visible(_model.IsJellyfinConnected);
            form.Visibility = Visible(!_model.IsJellyfinConnected);
        });
        panel.Children.Add(Status(() => _model.JellyfinStatus));
        return panel;
    }

    private bool CanConnectJellyfin() => !_model.IsJellyfinConnecting && _model.JellyfinServerUrl.Length > 0
        && _model.JellyfinUsername.Length > 0 && _model.JellyfinPassword.Length > 0;

    private FrameworkElement LocalFolder()
    {
        var panel = new StackPanel();
        _updates.Add(() => panel.Visibility = Visible(_model.ProviderType == ProviderType.Local));
        panel.Children.Add(Status(() =>
            _model.LocalFolderName.Length == 0 ? "Choose a folder of artwork." : _model.LocalFolderName));
        var choose = Button("C_hoose folder…", _model.ChooseLocalFolder);
        _updates.Add(() => SetLabel(choose, _model.LocalFolder is null ? "C_hoose folder…" : "C_hange folder…"));
        panel.Children.Add(Row(choose));
        return panel;
    }

    private FrameworkElement LibrariesSection()
    {
        var section = Section(out var heading, "Libraries");
        _updates.Add(() => heading.Text = _model.ProviderType == ProviderType.Local ? "Folders" : "Libraries");
        section.Children.Add(Check("All li_braries", () => _model.AllLibraries, v => _model.AllLibraries = v));

        var list = new StackPanel();
        section.Children.Add(Bounded(list));
        IReadOnlyList<MediaLibrary>? shown = null;
        _updates.Add(() =>
        {
            if (!ReferenceEquals(shown, _model.DiscoveredLibraries))
            {
                shown = _model.DiscoveredLibraries;
                list.Children.Clear();
                foreach (var library in shown)
                    list.Children.Add(ItemCheck(library.Name, library.Id, _model.SetLibrarySelected));
            }
            foreach (CheckBox box in list.Children) box.IsChecked = _model.IsLibrarySelected((string)box.Tag);
        });
        section.Children.Add(Note(() => _model.DiscoveredLibraries.Count == 0
            ? "Connect and refresh to see available libraries." : ""));
        section.Children.Add(Note(() => !_model.AllLibraries && _model.SelectedLibraryIds.Count == 0
            ? "No libraries selected. Select a library to display artwork." : ""));
        return section;
    }

    private FrameworkElement FiltersSection()
    {
        var section = Section(out _, "Personalize selection");
        _updates.Add(() => section.Visibility = Visible(_model.FilterCapabilities.HasFilters));
        var favorites = Check("_Favorites only", () => _model.MediaFilter.FavoritesOnly,
            v => _model.MediaFilter = _model.MediaFilter with { FavoritesOnly = v });
        var unwatched = Check("Unwatc_hed only", () => _model.MediaFilter.UnwatchedOnly,
            v => _model.MediaFilter = _model.MediaFilter with { UnwatchedOnly = v });
        _updates.Add(() =>
        {
            favorites.Visibility = Visible(_model.FilterCapabilities.SupportsFavorites);
            unwatched.Visibility = Visible(_model.FilterCapabilities.SupportsUnwatched);
        });
        section.Children.Add(favorites);
        section.Children.Add(unwatched);
        section.Children.Add(ChoiceList("Genres", () => _model.FilterCapabilities.SupportsGenres,
            () => _model.FilterOptions.Genres, () => _model.MediaFilter.Genres, _model.SetGenre));
        section.Children.Add(ChoiceList("Collections", () => _model.FilterCapabilities.SupportsCollections,
            () => _model.FilterOptions.Collections, () => _model.MediaFilter.Collections, _model.SetCollection));
        section.Children.Add(Secondary("Within each list, any selected choice matches. Different filters are combined."));
        section.Children.Add(Note(() => _model.FilterStatus));
        section.Children.Add(Row(
            Button("Refresh available filters", _model.RefreshFilterOptions, () => _model.IsConnected),
            Button("Reset filters", () => _model.MediaFilter = new MediaFilter())));
        return section;
    }

    private Expander ChoiceList(string title, Func<bool> supported, Func<IReadOnlyList<string>> available,
        Func<IReadOnlyList<string>> selected, Action<string, bool> select)
    {
        var list = new StackPanel();
        var expander = new Expander { Content = Bounded(list), Focusable = false, Margin = new Thickness(0, 4, 0, 4) };
        List<string> shown = [];
        _updates.Add(() =>
        {
            var chosen = selected();
            expander.Visibility = Visible(supported());
            var header = chosen.Count == 0 ? $"{title} · All"
                : string.Create(CultureInfo.InvariantCulture, $"{title} · {chosen.Count} selected");
            expander.Header = header;
            AutomationProperties.SetName(expander, header);
            // Saved choices stay listed even when the server no longer offers them.
            var values = available().Concat(chosen).Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCulture).ToList();
            if (!values.SequenceEqual(shown))
            {
                shown = values;
                list.Children.Clear();
                foreach (var value in values) list.Children.Add(ItemCheck(value, value, select));
            }
            foreach (CheckBox box in list.Children) box.IsChecked = chosen.Contains((string)box.Tag);
        });
        return expander;
    }

    private FrameworkElement DisplaySection()
    {
        var section = Section(out _, "Display");
        section.Children.Add(Choice("Artwork", Enum.GetValues<ImageSourceType>(), v => v.DisplayName(),
            () => _model.ImageSource, v => _model.ImageSource = v));
        section.Children.Add(Choice("Framing", Enum.GetValues<ArtworkFraming>(), v => v.DisplayName(),
            () => _model.ArtworkFraming, v => _model.ArtworkFraming = v));

        var advanced = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var rows = Count("Row_s", "Rows", () => _model.GridRows, v => _model.GridRows = v);
        var columns = Count("Colum_ns", "Columns", () => _model.GridColumns, v => _model.GridColumns = v);
        _updates.Add(() => columns.IsEnabled = !_model.GridAutoColumns);
        advanced.Children.Add(Row(rows, columns));
        advanced.Children.Add(Check("Fit columns to each display", () => _model.GridAutoColumns,
            v => _model.GridAutoColumns = v));
        advanced.Children.Add(Range("Delay between changes", "Delay between changes", 2, () => 120, 1,
            () => _model.RotationInterval, v => _model.RotationInterval = v,
            v => "Every " + Seconds(v)));
        advanced.Children.Add(Range("Fade duration", "Fade duration", 0.2,
            () => Math.Min(3, _model.RotationInterval - 0.5), 0.1,
            () => _model.TransitionDuration, v => _model.TransitionDuration = v,
            v => "Fades over " + Seconds(v)));
        advanced.Children.Add(Check("Show title before each change", () => _model.ShowTitleReveal,
            v => _model.ShowTitleReveal = v));
        var title = Range("Title duration", "Title duration", 0.5,
            () => Math.Max(0.5, _model.RotationInterval - _model.TransitionDuration), 0.5,
            () => _model.TitleDisplayDuration, v => _model.TitleDisplayDuration = v,
            v => "Shown for " + Seconds(v));
        _updates.Add(() => title.Visibility = Visible(_model.ShowTitleReveal));
        advanced.Children.Add(title);

        var expander = new Expander { Header = "Advanced display controls", Content = advanced, Focusable = false };
        AutomationProperties.SetName(expander, "Advanced display controls");
        section.Children.Add(expander);
        return section;
    }

    private FrameworkElement OfflineSection()
    {
        var section = Section(out _, "Offline artwork and storage");
        section.Children.Add(Note(() => string.Create(CultureInfo.InvariantCulture,
            $"{_model.OfflineReadiness.ReadyTitles} titles prepared for offline playback.")));
        section.Children.Add(Note(() => _model.OfflineReadiness.LastPreparedDate is { } date
            ? $"Last preparation: {Ago(DateTimeOffset.UtcNow - date)}" : ""));
        section.Children.Add(Note(() => _model.CacheMessage.Length == 0
            ? "Cached artwork remains available when your server is offline." : _model.CacheMessage));
        section.Children.Add(Row(
            Button("Prepare offline artwor_k", _model.PrepareForOffline,
                () => _model.IsConnected && !_model.IsManagingCache),
            Button("_Refresh artwork", _model.RefreshArtwork, () => _model.IsConnected && !_model.IsManagingCache),
            Button("Clear cach_e", _model.ClearCache, () => !_model.IsManagingCache)));

        var progress = new ProgressBar { Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(progress, "Preparing artwork");
        _updates.Add(() =>
        {
            var current = _model.PreparationProgress;
            progress.Visibility = Visible(_model.IsManagingCache);
            progress.IsIndeterminate = current is null;
            progress.Maximum = Math.Max(1, current?.Total ?? 1);
            progress.Value = current?.Completed ?? 0;
        });
        section.Children.Add(progress);
        section.Children.Add(Row(Button("Cancel preparation", () => _model.CancelArtworkPreparation(),
            visible: () => _model.IsManagingCache)));
        section.Children.Add(Status(() => _model.PreparationMessage));
        section.Children.Add(Secondary("Preparation downloads up to 200 titles per run and keeps up to 512 MB. Refresh keeps existing artwork until a replacement downloads. Clear cache removes saved images immediately."));
        return section;
    }

    // ===== Controls =====

    private static StackPanel Section(out TextBlock heading, string title)
    {
        var section = new StackPanel { Margin = new Thickness(0, 8, 0, 24) };
        heading = new TextBlock
        {
            Text = title,
            FontFamily = HeadingFont,
            FontWeight = FontWeights.SemiBold,
            FontSize = 18,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        section.Children.Add(heading);
        return section;
    }

    private Button Button(string label, Action click, Func<bool>? enabled = null, Func<bool>? visible = null)
    {
        var button = new Button { Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(12, 5, 12, 5) };
        SetLabel(button, label);
        button.Click += (_, _) => Edit(click);
        if (enabled is not null) _updates.Add(() => button.IsEnabled = enabled());
        if (visible is not null) _updates.Add(() => button.Visibility = Visible(visible()));
        return button;
    }

    // AccessText, because the accent style's template shows the underscore of a plain string.
    private static void SetLabel(Button button, string label)
    {
        if (button.Content is AccessText shown && shown.Text == label) return;
        button.Content = new AccessText { Text = label };
        AutomationProperties.SetName(button, label.Replace("_", "", StringComparison.Ordinal));
    }

    private static void ShowSelected(Button button, bool selected)
    {
        if (selected)
        {
            button.SetResourceReference(StyleProperty, "AccentButtonStyle");
            AutomationProperties.SetItemStatus(button, "Selected");
        }
        else
        {
            button.ClearValue(StyleProperty);
            button.ClearValue(AutomationProperties.ItemStatusProperty);
        }
    }

    private CheckBox Check(string label, Func<bool> get, Action<bool> set)
    {
        var box = new CheckBox { Content = label };
        OnToggled(box, set);
        _updates.Add(() => box.IsChecked = get());
        return box;
    }

    // Checked and Unchecked, not Click: UI Automation toggles a box without raising Click.
    private void OnToggled(CheckBox box, Action<bool> set)
    {
        RoutedEventHandler changed = (_, _) => Edit(() => set(box.IsChecked == true));
        box.Checked += changed;
        box.Unchecked += changed;
    }

    // Names from a server are shown as they are: an underscore is not an access key.
    private CheckBox ItemCheck(string name, string tag, Action<string, bool> set)
    {
        var box = new CheckBox { Content = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap }, Tag = tag };
        AutomationProperties.SetName(box, name);
        OnToggled(box, value => set(tag, value));
        return box;
    }

    private FrameworkElement Choice<T>(string title, T[] values, Func<T, string> label, Func<T> get, Action<T> set)
        where T : struct, Enum
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 2) });
        var options = new WrapPanel();
        AutomationProperties.SetName(options, title);
        var group = Guid.NewGuid().ToString("N");
        foreach (var value in values)
        {
            var button = new RadioButton { Content = label(value), GroupName = group, Margin = new Thickness(0, 0, 16, 0) };
            AutomationProperties.SetHelpText(button, title);
            button.Checked += (_, _) => Edit(() => set(value));
            _updates.Add(() => button.IsChecked = EqualityComparer<T>.Default.Equals(get(), value));
            options.Children.Add(button);
        }
        panel.Children.Add(options);
        return panel;
    }

    private TextBox Field(Panel panel, string label, Func<string> get, Action<string> set)
    {
        var box = new TextBox { Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(box, label.Replace("_", "", StringComparison.Ordinal));
        box.TextChanged += (_, _) => Edit(() => set(box.Text));
        _updates.Add(() =>
        {
            if (box.Text != get()) box.Text = get();
        });
        panel.Children.Add(new Label { Content = label, Target = box, Padding = new Thickness(0, 0, 0, 2) });
        panel.Children.Add(box);
        return box;
    }

    private FrameworkElement Count(string label, string name, Func<int> get, Action<int> set)
    {
        var combo = new ComboBox { MinWidth = 80 };
        for (var i = 1; i <= 10; i++) combo.Items.Add(i);
        AutomationProperties.SetName(combo, name);
        combo.SelectionChanged += (_, _) => Edit(() =>
        {
            if (combo.SelectedItem is int value) set(value);
        });
        _updates.Add(() => combo.SelectedItem = get());
        var panel = new StackPanel { Margin = new Thickness(0, 0, 16, 8) };
        panel.Children.Add(new Label { Content = label, Target = combo, Padding = new Thickness(0, 0, 0, 2) });
        panel.Children.Add(combo);
        return panel;
    }

    private FrameworkElement Range(string label, string name, double minimum, Func<double> maximum, double step,
        Func<double> get, Action<double> set, Func<double, string> words)
    {
        var slider = new Slider
        {
            Minimum = minimum,
            Maximum = maximum(),
            TickFrequency = step,
            SmallChange = step,
            LargeChange = step * 5,
            IsSnapToTickEnabled = true,
        };
        AutomationProperties.SetName(slider, name);
        var value = new TextBlock();
        slider.ValueChanged += (_, _) => Edit(() => set(Math.Round(slider.Value, 1)));
        _updates.Add(() =>
        {
            slider.Maximum = maximum();
            slider.Value = get();
            value.Text = words(get());
            AutomationProperties.SetHelpText(slider, value.Text);
            AutomationProperties.SetItemStatus(slider, value.Text);
        });
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        panel.Children.Add(new Label { Content = label, Target = slider, Padding = new Thickness(0) });
        panel.Children.Add(slider);
        panel.Children.Add(value);
        return panel;
    }

    private static string Seconds(double value) =>
        value == 1 ? "1 second" : string.Create(CultureInfo.InvariantCulture, $"{value:0.#} seconds");

    internal static string Ago(TimeSpan elapsed)
    {
        var (count, unit) = elapsed.TotalMinutes < 1 ? (0, "")
            : elapsed.TotalHours < 1 ? ((int)elapsed.TotalMinutes, "minute")
            : elapsed.TotalDays < 1 ? ((int)elapsed.TotalHours, "hour")
            : ((int)elapsed.TotalDays, "day");
        return count == 0 ? "just now"
            : string.Create(CultureInfo.InvariantCulture, $"{count} {unit}{(count == 1 ? "" : "s")} ago");
    }

    private static TextBlock Secondary(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return block;
    }

    /// <summary>Secondary text that hides when empty.</summary>
    private TextBlock Note(Func<string> text)
    {
        var block = Status(text);
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return block;
    }

    /// <summary>Text that hides when empty and is announced when it changes.</summary>
    private TextBlock Status(Func<string> text)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) };
        AutomationProperties.SetLiveSetting(block, AutomationLiveSetting.Polite);
        _updates.Add(() =>
        {
            var current = text();
            block.Visibility = Visible(current.Length > 0);
            if (block.Text == current) return;
            block.Text = current;
            if (current.Length > 0)
                UIElementAutomationPeer.CreatePeerForElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        });
        return block;
    }

    private FrameworkElement Busy(string? label, Func<bool> busy)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 2, 0, 6) };
        if (label is not null) panel.Children.Add(new TextBlock { Text = label });
        var bar = new ProgressBar { IsIndeterminate = true };
        AutomationProperties.SetName(bar, label ?? "Working");
        panel.Children.Add(bar);
        _updates.Add(() =>
        {
            panel.Visibility = Visible(busy());
            bar.IsIndeterminate = busy(); // an unseen bar need not animate
        });
        return panel;
    }

    private static WrapPanel Row(params UIElement[] children)
    {
        var row = new WrapPanel();
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    // Each check box is a tab stop, and focusing one scrolls it into view.
    private static ScrollViewer Bounded(UIElement content)
    {
        var list = new ScrollViewer
        {
            Content = content,
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false,
        };
        // A scroll viewer keeps the wheel even with nowhere to go, which would stall the page.
        list.PreviewMouseWheel += (_, e) =>
        {
            var canScroll = e.Delta > 0 ? list.VerticalOffset > 0 : list.VerticalOffset < list.ScrollableHeight;
            if (canScroll || list.Parent is not UIElement parent) return;
            e.Handled = true;
            parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
        };
        return list;
    }

    private static void Add(Grid grid, UIElement child, int row)
    {
        Grid.SetRow(child, row);
        grid.Children.Add(child);
    }

    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
