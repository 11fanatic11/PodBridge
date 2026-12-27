using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace PodBridge.App;

public partial class MainWindow : Window
{
    private readonly AppController _controller = new();
    private readonly Forms.NotifyIcon _tray;
    private readonly DispatcherTimer _meter;
    private readonly StringBuilder _log = new();
    private bool _quitting;
    private bool _toldAboutTray;
    private bool _loadingOptions = true;

    public MainWindow(bool startHidden)
    {
        App.ApplyTheme(_controller.Settings.LightTheme);
        InitializeComponent();
        DataContext = _controller;
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 20);

        var iconUri = new Uri("pack://application:,,,/PodBridge;component/Assets/PodBridge.ico");
        var frames = BitmapDecoder.Create(iconUri, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;
        Icon = Logo.Source = frames.OrderByDescending(f => f.PixelWidth).First();
        using (var stream = Application.GetResourceStream(iconUri).Stream)
        {
            _tray = new Forms.NotifyIcon
            {
                Icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize),
                Text = "PodBridge",
                Visible = true,
                ContextMenuStrip = BuildMenu(),
            };
        }
        _tray.DoubleClick += (_, _) => ShowWindow();

        _controller.LogLine += line =>
        {
            _log.AppendLine(line);
            if (_log.Length > 20000) _log.Remove(0, _log.Length - 15000);
            LogBox.Text = _log.ToString();
            LogBox.ScrollToEnd();
        };
        _controller.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppController.FirewallProblem))
                FirewallBanner.Visibility = _controller.FirewallProblem ? Visibility.Visible : Visibility.Collapsed;
            if (e.PropertyName == nameof(AppController.HasSpeakers))
                EmptyHint.Visibility = _controller.HasSpeakers ? Visibility.Collapsed : Visibility.Visible;
        };

        _controller.Start();
        StartWithWindows.IsChecked = _controller.Settings.StartWithWindows;
        StartMinimized.IsChecked = _controller.Settings.StartMinimized;
        SelectSource();
        ShowThemeGlyph();
        _loadingOptions = false;

        _meter = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _meter.Tick += (_, _) => Meter.Value = _controller.Level;
        _meter.Start();

        SourceInitialized += (_, _) => ColourTitleBar();
        if (!startHidden && !_controller.Settings.StartMinimized) ShowWindow();
    }

    private Forms.ContextMenuStrip BuildMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open PodBridge", null, (_, _) => ShowWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, async (_, _) => await QuitAsync());
        return menu;
    }

    internal void ShowWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_quitting)
        {
            e.Cancel = true;
            Hide();
            if (!_toldAboutTray)
            {
                _toldAboutTray = true;
                _tray.ShowBalloonTip(3000, "PodBridge is still running",
                    "Your HomePods keep playing. Right-click this icon to quit.", Forms.ToolTipIcon.Info);
            }
            return;
        }
        base.OnClosing(e);
    }

    private async void OnExit(object sender, RoutedEventArgs e) => await QuitAsync();

    private async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        Hide();                     // disconnecting the HomePods can take a moment
        _meter.Stop();
        _tray.Visible = false;
        await _controller.ShutdownAsync();
        _tray.Dispose();
        Application.Current.Shutdown();
    }

    // ---- theme -----------------------------------------------------------------------------

    private void OnTheme(object sender, RoutedEventArgs e)
    {
        bool light = !_controller.Settings.LightTheme;
        _controller.SetLightTheme(light);
        App.ApplyTheme(light);
        ShowThemeGlyph();
        ColourTitleBar();
    }

    private void ShowThemeGlyph()
    {
        bool light = _controller.Settings.LightTheme;
        ThemeGlyph.Text = light ? "\uE708" : "\uE706";          // moon / sun: what a click switches to
        ThemeButton.ToolTip = light ? "Switch to dark mode" : "Switch to light mode";
        System.Windows.Automation.AutomationProperties.SetName(ThemeButton, (string)ThemeButton.ToolTip);
    }

    private void ColourTitleBar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        int dark = _controller.Settings.LightTheme ? 0 : 1;
        DwmSetWindowAttribute(handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));

        // Match the title bar to the theme instead of the Windows accent colour (Windows 11 only).
        int caption = ColorRef("Bg"), text = ColorRef("Ink");
        DwmSetWindowAttribute(handle, 35 /* DWMWA_CAPTION_COLOR */, ref caption, sizeof(int));
        DwmSetWindowAttribute(handle, 36 /* DWMWA_TEXT_COLOR */, ref text, sizeof(int));
    }

    private static int ColorRef(string brush)
    {
        var color = ((System.Windows.Media.SolidColorBrush)Application.Current.Resources[brush]).Color;
        return color.R | (color.G << 8) | (color.B << 16);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    // ---- controls --------------------------------------------------------------------------

    private void OnPictureRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SpeakerVM vm } element) return;
        var menu = new ContextMenu { PlacementTarget = element };
        foreach (var finish in HomePodImages.For(vm.Info.Model))
        {
            var item = new MenuItem { Header = finish.Label, IsChecked = finish == vm.Finish };
            item.Click += async (_, _) => await _controller.ChooseFinishAsync(vm, finish);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void SelectSource()
    {
        var wanted = _controller.Devices.FirstOrDefault(d => d.Id == _controller.CaptureDevice) ?? _controller.Devices[0];
        SourceBox.SelectedItem = wanted;
    }

    private async void OnSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingOptions || SourceBox.SelectedItem is not DeviceChoice choice) return;
        await _controller.ChangeCaptureDeviceAsync(choice.Id);
    }

    private void OnSourceOpened(object? sender, EventArgs e)
    {
        var current = SourceBox.SelectedItem as DeviceChoice;
        _loadingOptions = true;
        _controller.RefreshDevices();
        SourceBox.SelectedItem = _controller.Devices.FirstOrDefault(d => d.Id == current?.Id) ?? _controller.Devices[0];
        _loadingOptions = false;
    }

    private async void OnRescan(object sender, RoutedEventArgs e) => await _controller.RescanAsync();
    private async void OnChime(object sender, RoutedEventArgs e) => await _controller.PlayChimeAsync();
    private async void OnFixFirewall(object sender, RoutedEventArgs e) => await _controller.FixFirewallAsync();
    private void OnCopyLog(object sender, RoutedEventArgs e) => Clipboard.SetText(_log.ToString());

    private void OnStartupOptions(object sender, RoutedEventArgs e)
    {
        if (_loadingOptions) return;
        _controller.SetStartWithWindows(StartWithWindows.IsChecked == true);
        _controller.SetStartMinimized(StartMinimized.IsChecked == true);
    }
}
