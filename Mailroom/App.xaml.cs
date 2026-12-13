using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace Mailroom;

public partial class App : Application
{
    // One Mailroom at a time (and one --demo beside it): starting it again brings the open one's window back, and --quit
    // ends it (install.ps1 and the click test use that, since closing the window only puts Mailroom in the notification area).
    static EventWaitHandle? show, quit;

    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int process);

    public App()
    {
        InitializeComponent();
        // A crash leaves its reason in crash.log next to the mail, not only in a Windows error report.
        UnhandledException += (_, e) => File.AppendAllText(Path.Combine(Paths.Data, "crash.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e.Exception}{Environment.NewLine}");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs();
        // --demo opens a sample mailbox in its own database and never signs in.
        var demo = commandLine.Contains("--demo");
        var name = demo ? "Mailroom-demo" : "Mailroom";
        show = new(false, EventResetMode.AutoReset, name + "-show", out var first);
        quit = new(false, EventResetMode.AutoReset, name + "-quit");
        if (!first || commandLine.Contains("--quit"))
        {
            if (!first)
            {
                AllowSetForegroundWindow(-1); // ASFW_ANY: Windows lets the open Mailroom come to the front, as this one was started there
                (commandLine.Contains("--quit") ? quit : show).Set();
            }
            Exit();
            return;
        }
        Directory.CreateDirectory(Paths.Data);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(Paths.Data, "WebView2"));
        var store = new Store(Path.Combine(Paths.Data, demo ? "demo.db" : "mail.db"));
        if (demo) store.SeedDemo();
        var window = new MainWindow(store, demo);
        ThreadPool.RegisterWaitForSingleObject(show, (_, _) => window.DispatcherQueue.TryEnqueue(window.Bring), null, -1, false);
        ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => window.DispatcherQueue.TryEnqueue(window.Quit), null, -1, false);
        window.Activate();
    }
}
