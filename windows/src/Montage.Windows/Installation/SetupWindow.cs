using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using static Montage.Windows.WindowParts;

namespace Montage.Windows.Installation;

internal enum SetupPage { Welcome, Licence, Choices, Installing, Failed, Finished }

/// <summary>The setup wizard. It reads what is installed once, as it opens.</summary>
internal sealed class SetupWindow : Window
{
    private readonly Installer _installer;
    private readonly string _runningFile;
    private readonly string _version;
    private readonly Func<Window, bool> _askToClose;
    private readonly Action _openOptions;
    private readonly Action<string, Exception> _failed;

    private readonly Grid _root = new();
    private readonly SetupStrip _strip = new();
    private readonly TextBlock _heading = new()
    {
        FontFamily = HeadingFont,
        FontWeight = FontWeights.SemiBold,
        FontSize = 22,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 14),
    };
    private readonly Border _body = new();
    private readonly Button _back = FooterButton("_Back");
    private readonly Button _next = FooterButton("_Next");
    private readonly Button _cancel = FooterButton("_Cancel");

    private readonly UIElement _welcome, _licence, _choices, _failure, _finished;
    private readonly CheckBox _select = new() { Content = "_Use Montage as my screensaver" };
    private readonly CheckBox _openAfter = new() { Content = "_Open Montage Options to choose your artwork" };
    private readonly ProgressBar _progress = new();
    private readonly TextBlock _error = Announced();
    private readonly TextBlock _result = Paragraph("");
    private readonly TextBlock _openError = Announced();

    public SetupWindow(Installer installer, string runningFile, string version, bool emulatedOnArm,
        Func<Window, bool> askToClose, Action openOptions, Action<string, Exception> failed)
    {
        _installer = installer;
        _runningFile = runningFile;
        _version = version;
        _askToClose = askToClose;
        _openOptions = openOptions;
        _failed = failed;

        var upgrade = installer.IsInstalled;
        _select.IsChecked = !upgrade || installer.IsSelected;
        _openAfter.IsChecked = !upgrade;
        _welcome = WelcomePage(upgrade, installer.InstalledVersion, emulatedOnArm);
        _licence = LicencePage();
        _choices = ChoicesPage();
        AutomationProperties.SetName(_progress, "Installing Montage");
        _progress.VerticalAlignment = VerticalAlignment.Top;
        _failure = Page(_error);
        _openError.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        _openError.Visibility = Visibility.Collapsed;
        _finished = Page(_result, _openAfter, _openError);

        Title = "Montage Setup";
#pragma warning disable WPF0001 // the Fluent theme is experimental
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
        UseLayoutRounding = true;
        Width = 640;
        Height = 460;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = Build();
        GoTo(SetupPage.Welcome);
        Loaded += (_, _) => Attend();
    }

    /// <summary>Whether an installation finished; it decides the exit code.</summary>
    public bool Installed { get; private set; }

    internal SetupPage Current { get; private set; }
    internal Grid Root => _root;
    internal string Heading => _heading.Text;
    internal Button BackButton => _back;
    internal Button NextButton => _next;
    internal Button CancelButton => _cancel;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (Current == SetupPage.Installing) e.Cancel = true;
    }

    private void GoTo(SetupPage page)
    {
        Current = page;
        _heading.Text = page switch
        {
            SetupPage.Welcome => "Welcome to Montage Setup",
            SetupPage.Licence => "Licence",
            SetupPage.Choices => "Choose how Montage is set up",
            SetupPage.Installing => "Installing Montage",
            SetupPage.Failed => "Montage was not installed",
            _ => "Montage is installed",
        };
        _body.Child = page switch
        {
            SetupPage.Welcome => _welcome,
            SetupPage.Licence => _licence,
            SetupPage.Choices => _choices,
            SetupPage.Installing => _progress,
            SetupPage.Failed => _failure,
            _ => _finished,
        };
        _strip.Lit = SetupStrip.Tiles * page switch
        {
            SetupPage.Welcome => 1,
            SetupPage.Licence => 2,
            SetupPage.Choices => 3,
            SetupPage.Finished => 5,
            _ => 4,
        } / 5;
        _progress.IsIndeterminate = page == SetupPage.Installing;

        var busy = page == SetupPage.Installing;
        _back.Visibility = page == SetupPage.Finished ? Visibility.Collapsed : Visibility.Visible;
        _back.IsEnabled = page is SetupPage.Licence or SetupPage.Choices or SetupPage.Failed;
        _next.Visibility = page == SetupPage.Failed ? Visibility.Collapsed : Visibility.Visible;
        _next.IsEnabled = !busy;
        if (!busy) SetLabel(_next, page switch
        {
            SetupPage.Choices => "_Install",
            SetupPage.Finished => "_Finish",
            _ => "_Next",
        });
        _cancel.Visibility = page == SetupPage.Finished ? Visibility.Collapsed : Visibility.Visible;
        _cancel.IsEnabled = !busy;
        SetLabel(_cancel, page == SetupPage.Failed ? "_Close" : "_Cancel");
        if (IsLoaded) Attend();
    }

    /// <summary>Puts the keyboard on the page's main button and has its heading read.</summary>
    private void Attend()
    {
        if (Current != SetupPage.Installing) (Current == SetupPage.Failed ? _cancel : _next).Focus();
        Announce(_heading);
        if (Current == SetupPage.Failed) Announce(_error);
    }

    private void Next()
    {
        switch (Current)
        {
            case SetupPage.Welcome: GoTo(SetupPage.Licence); break;
            case SetupPage.Licence: GoTo(SetupPage.Choices); break;
            case SetupPage.Choices: Install(); break;
            case SetupPage.Finished: Finish(); break;
        }
    }

    private void Back() => GoTo(Current switch
    {
        SetupPage.Licence => SetupPage.Welcome,
        SetupPage.Choices => SetupPage.Licence,
        _ => SetupPage.Choices,
    });

    private async void Install()
    {
        var select = _select.IsChecked == true;
        GoTo(SetupPage.Installing);
        try
        {
            if (!await InstallInBackground(select))
            {
                GoTo(SetupPage.Choices);
                return;
            }
        }
        catch (Exception error)
        {
            _failed("install.failed", error);
            _error.Text = error.Message;
            GoTo(SetupPage.Failed);
            return;
        }
        Installed = true;
        _result.Text = select
            ? "Montage starts when your PC has been idle for a while. To change how long, open Start and search for Change screen saver."
            : "Montage is not your current screensaver. To use it, run this setup again.";
        GoTo(SetupPage.Finished);
    }

    // Off the UI thread, which stays responsive, and STA for the shortcut's COM object.
    private Task<bool> InstallInBackground(bool select)
    {
        var done = new TaskCompletionSource<bool>();
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(_installer.Install(_runningFile, _version, select,
                    () => Dispatcher.Invoke(() => _askToClose(this))));
            }
            catch (Exception error) { done.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private void Finish()
    {
        if (_openAfter.IsChecked == true)
        {
            try { _openOptions(); }
            catch (Exception error)
            {
                _failed("setup.options.failed", error);
                // Stays open to say so; Finish then only closes.
                _openAfter.IsChecked = false;
                _openError.Text = "Montage Options could not be opened. " + error.Message;
                _openError.Visibility = Visibility.Visible;
                Announce(_openError);
                return;
            }
        }
        Close();
    }

    // ===== Layout =====

    private Grid Build()
    {
        _root.SetResourceReference(Panel.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });
        _root.ColumnDefinitions.Add(new ColumnDefinition());
        _root.RowDefinitions.Add(new RowDefinition());
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.Children.Add(_strip);

        AutomationProperties.SetHeadingLevel(_heading, AutomationHeadingLevel.Level1);
        AutomationProperties.SetLiveSetting(_heading, AutomationLiveSetting.Polite);
        var page = new DockPanel { Margin = new Thickness(24, 20, 24, 12) };
        DockPanel.SetDock(_heading, Dock.Top);
        page.Children.Add(_heading);
        page.Children.Add(_body);
        Grid.SetColumn(page, 1);
        _root.Children.Add(page);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(24, 12, 24, 12),
        };
        _back.Click += (_, _) => Back();
        _next.Click += (_, _) => Next();
        _next.IsDefault = true;
        _next.SetResourceReference(StyleProperty, "AccentButtonStyle");
        _cancel.Click += (_, _) => Close();
        _cancel.IsCancel = true;
        _cancel.Margin = new Thickness(16, 0, 0, 0);
        buttons.Children.Add(_back);
        buttons.Children.Add(_next);
        buttons.Children.Add(_cancel);

        var line = new Border { Height = 1 };
        line.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
        var footer = new StackPanel();
        footer.Children.Add(line);
        footer.Children.Add(buttons);
        Grid.SetRow(footer, 1);
        Grid.SetColumnSpan(footer, 2);
        _root.Children.Add(footer);
        return _root;
    }

    // ===== Pages =====

    private UIElement WelcomePage(bool upgrade, string? installed, bool emulatedOnArm)
    {
        const string kept = "Your settings, sign-in and saved artwork are kept.";
        var change = !upgrade
            ? $"This installs Montage {_version} for your Windows account. It does not need administrator rights."
            : installed is null ? $"This replaces the copy of Montage already installed with {_version}. {kept}"
            : installed == _version ? $"Montage {_version} is already installed. Continuing installs it again. {kept}"
            : $"This replaces Montage {installed} with {_version}. {kept}";
        var page = Page(Paragraph("Montage is a screensaver that shows artwork from Plex, Jellyfin or a folder of pictures."),
            Paragraph(change));
        if (emulatedOnArm)
            ((Panel)page.Content).Children.Add(
                Paragraph("This PC has an Arm processor. Montage will run, but the arm64 setup file suits it better."));
        return page;
    }

    // The text takes what height is left and scrolls by itself, so this page is not in a ScrollViewer.
    private static UIElement LicencePage()
    {
        using var resource = typeof(SetupWindow).Assembly.GetManifestResourceStream("LICENSE")!;
        var text = new TextBox
        {
            Text = new StreamReader(resource).ReadToEnd(),
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontSize = 11,
        };
        AutomationProperties.SetName(text, "Licence text");
        var intro = Paragraph("Montage is free software under the GNU General Public License, version 3. "
            + "You do not have to accept it to use Montage. It applies if you share or change the program.");
        DockPanel.SetDock(intro, Dock.Top);
        var page = new DockPanel();
        page.Children.Add(intro);
        page.Children.Add(text);
        return page;
    }

    private UIElement ChoicesPage()
    {
        const string note = "Windows lists Montage in Screen Saver Settings only while it is selected. "
            + "To choose it later, run this setup again.";
        AutomationProperties.SetHelpText(_select, note);
        var explanation = Secondary(note);
        explanation.Margin = new Thickness(28, 0, 0, 20);
        return Page(_select, explanation, Paragraph("Montage Options is added to the Start menu."),
            Paragraph($"Installs to {_installer.InstallDirectory}"));
    }

    private static ScrollViewer Page(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var child in children) panel.Children.Add(child);
        return new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    }

    private static TextBlock Paragraph(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };

    private static TextBlock Announced()
    {
        var block = Paragraph("");
        AutomationProperties.SetLiveSetting(block, AutomationLiveSetting.Polite);
        return block;
    }

    private static Button FooterButton(string label)
    {
        var button = new Button { MinWidth = 88, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        SetLabel(button, label);
        return button;
    }
}
