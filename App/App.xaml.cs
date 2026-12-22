using System;
using System.Linq;
using System.Threading;
using System.Windows;

namespace PodBridge.App;

public partial class App : Application
{
    private Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // A test copy (PODBRIDGE_HOME set) may run next to the real one.
        var name = AppSettings.HomeOverride == null ? @"Local\PodBridge.SingleInstance" : @"Local\PodBridge.TestInstance";
        _single = new Mutex(true, name, out bool first);
        if (!first)
        {
            MessageBox.Show("PodBridge is already running. Look for its icon near the clock.", "PodBridge");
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
    }

    public static void ApplyTheme(bool light) =>
        Current.Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/PodBridge;component/Themes/{(light ? "Light" : "Dark")}.xaml", UriKind.Relative),
        };
}
