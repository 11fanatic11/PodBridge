using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace PodBridge.App;

public partial class App : Application
{
    private Mutex? _single;
    private EventWaitHandle? _show;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // A test copy (PODBRIDGE_HOME set) may run next to the real one.
        var name = AppSettings.HomeOverride == null ? @"Local\PodBridge.SingleInstance" : @"Local\PodBridge.TestInstance";
        _single = new Mutex(true, name, out bool first);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Show");
        if (!first)
        {
            // Started again, usually from the shortcut: bring up the copy that is already running.
            if (!e.Args.Contains("--minimized"))
            {
                AllowSetForegroundWindow(-1);      // we have the user's click; pass that right on
                _show.Set();
            }
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "PodBridge hit a problem", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };

        var window = new MainWindow(e.Args.Contains("--minimized"));
        MainWindow = window;
        ThreadPool.RegisterWaitForSingleObject(_show,
            (_, _) => Dispatcher.BeginInvoke(window.ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    public static void ApplyTheme(bool light) =>
        Current.Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/PodBridge;component/Themes/{(light ? "Light" : "Dark")}.xaml", UriKind.Relative),
        };
}
