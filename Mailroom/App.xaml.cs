using Microsoft.UI.Xaml;

namespace Mailroom;

public partial class App : Application
{
    Window? window;

    public App()
    {
        InitializeComponent();
        // A crash leaves its reason in crash.log next to the mail, not only in a Windows error report.
        UnhandledException += (_, e) => File.AppendAllText(Path.Combine(Paths.Data, "crash.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e.Exception}{Environment.NewLine}");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // --demo opens a sample mailbox in its own database and never signs in.
        var demo = Environment.GetCommandLineArgs().Contains("--demo");
        Directory.CreateDirectory(Paths.Data);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(Paths.Data, "WebView2"));
        var store = new Store(Path.Combine(Paths.Data, demo ? "demo.db" : "mail.db"));
        if (demo) store.SeedDemo();
        window = new MainWindow(store, demo);
        window.Activate();
    }
}
