using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Identity.Client;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Text;

namespace Mailroom;

public sealed record FolderRow(string? Id, string Name, string Count, Thickness Pad, bool Header = false, string Kind = "", Brush? Dot = null,
    long Account = 0, bool Hidden = false, string? Speak = null)
{
    public override string ToString() => Speak ?? Name + (Kind != "" ? ", " + Kind : "") + (Count != "" ? $", {Count} unread" : ""); // what a screen reader says
}

// A row of the message list. A new read or flag state redraws its text in place, so the row itself stays on screen.
public sealed class MsgItem(Msg m) : INotifyPropertyChanged
{
    public Msg M { get; private set; } = m;
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Set(Msg m) { if (M == m) return; M = m; PropertyChanged?.Invoke(this, new(nameof(M))); }
    public override string ToString() => M.ToString(); // what a screen reader says
}

// A row of the folder pane, changed in place the same way: a new count, or an account collapsing. A replaced row is taken
// out and faded back in by the list, so an account's name would vanish and come back as it collapses.
public sealed class FolderItem(FolderRow r) : INotifyPropertyChanged
{
    public FolderRow R { get; private set; } = r;
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Set(FolderRow r) { if (R == r) return; R = r; PropertyChanged?.Invoke(this, new(nameof(R))); }
    public override string ToString() => R.ToString(); // what a screen reader says
}

public static class Ui
{
    static SolidColorBrush B(uint rgb) => new(ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    // ponytail: colour by account id, so a removed account shifts nobody else's; a colour picker when someone wants their own
    static readonly SolidColorBrush[] Palette = [B(0x60CDFF), B(0xF7A35C), B(0xC3B6FF), B(0x6CCB5F), B(0xFF8A80)];
    static readonly SolidColorBrush White = B(0xFFFFFF);

    public static Brush Dot(long accountId) => Palette[(int)(Math.Max(accountId - 1, 0) % Palette.Length)];
    // In the message list the dot only tells accounts apart, so it stays empty while there is one account.
    public static bool ManyAccounts;
    public static Brush? RowDot(long accountId) => ManyAccounts ? Dot(accountId) : null;
    public static Brush SubjectColor(bool isRead) => isRead ? White : Palette[0];
    public static FontWeight Weight(bool isRead) => isRead ? FontWeights.Normal : FontWeights.SemiBold;
    public static FontWeight Bold(bool on) => on ? FontWeights.SemiBold : FontWeights.Normal;
    public static Visibility Shown(Brush? b) => b != null ? Visibility.Visible : Visibility.Collapsed;

    public static string When(DateTimeOffset t)
    {
        var l = t.LocalDateTime;
        return l.Date == DateTime.Today ? l.ToString("HH:mm") : l > DateTime.Today.AddDays(-6) ? l.ToString("ddd HH:mm") : l.ToString("dd/MM/yyyy");
    }
}

public sealed partial class MainWindow : Window
{
    const string All = "*all";

    // Mail HTML is untrusted: scripts are off, and this policy blocks every remote load (tracking pictures included) until Show pictures.
    // Dark: mail with a dark design of its own shows in it ("own", MailLook); other mail is inverted ("inv") and pictures inverted back, so
    // mail written for white paper reads on the card (#27272C). Blocked pictures stay inverted so their alt text reads.
    // The mail goes in #m, where the next one is swapped in with its class (Show). The page has no doctype (quirks mode), where a
    // table does not take its parent's text colour; senders design for mail apps where it does, so it does here too (:where adds no weight).
    static string Page(string html, bool pics, bool light) =>
        $"<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:{(pics ? " https: http:" : "")}; style-src 'unsafe-inline'; font-src data:\">"
        + "<style>html{background:#fff;color-scheme:light}body{font-family:'Segoe UI',sans-serif;font-size:14px;margin:12px;color:#1b1b1b;overflow-wrap:anywhere}"
        + ":where(#m) table{color:inherit}"
        + (light ? "" : "html{background:#27272c!important}body{background:transparent!important;margin:0}#m.own{color:#e6e6e6;color-scheme:dark}"
            + $"#m.inv,#m.inv :is(video,picture,svg,[background],[style*=background-image i]{(pics ? ",img" : "")}){{filter:invert(1) hue-rotate(180deg)}}")
        + $"</style><div id=m class=\"{MailLook.Class(html, light)}\">" + MailLook.Fit(html, light) + "</div>";

    static readonly Regex RemotePic = new("""<img[^>]+src\s*=\s*["']?https?:""", RegexOptions.IgnoreCase);

    readonly Store store;
    readonly bool demo;
    // --demo-offline: every change fails, as with no connection.
    readonly bool demoOffline = Environment.GetCommandLineArgs().Contains("--demo-offline");
    readonly CancellationTokenSource cts = new();
    GraphSync? sync;
    GmailSync? gmail;
    ImapSync? imap;
    string? folderId, readId, shownView;
    string html = "", senderEmail = ""; // the open message, and its From address ("" when not known)
    readonly HashSet<long> openHidden = []; // accounts whose [hidden] group is open; all start closed
    bool refreshing, pics, auto;
    (bool, bool)? pageLook; // pictures and white of the page in the reading pane
    bool pageLoading = true; // until a page has loaded, mail cannot be swapped into it
    ulong? pageNav; // the reading pane's page now loading, once WebView2 has given it a number
    int openIndex;
    ObservableCollection<MsgItem> shown = [];
    Msg? Picked => (MsgList.SelectedItem as MsgItem)?.M; // the message selected in the list
    readonly ObservableCollection<FolderItem> folderRows = [];
    string? reopen; // a message whose move failed, to open again once it is back in the list
    bool active; // the window is in front
    bool quitting; // Quit Mailroom, not the window's close button: the window really closes
    HashSet<string> seen = []; // Inbox messages that were there when Mailroom was last in front
    // Changes on their way to the server, shown in the list until the server's answer is stored. null = gone from this view.
    readonly Dictionary<string, Func<Msg, Msg?>> pending = [];
    bool unreadFirst; // the list's order: unread mail on top (Unread), or newest first
    readonly HashSet<string> onTop = []; // Unread: mail unread at some point in this view, kept on top so a mail does not drop away as you read it
    string? upToDate; DateTime upAt; // the last "up to date at" news in the status bar, and when it came
    Microsoft.UI.Dispatching.DispatcherQueueTimer? ticker; // counts that news's "(x seconds ago)" up

    public MainWindow(Store store, bool demo)
    {
        this.store = store;
        this.demo = demo;
        InitializeComponent();
        FolderList.ItemsSource = folderRows;
        unreadFirst = store.Pref("order") == "unread";
        OrderLook();
        Title = "Mailroom";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Mailroom.ico"));
        // Clicking the message that is already open (opened at start, or after a delete) marks it read too.
        MsgList.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is MsgItem { M: { IsRead: false } m } && m.Id == readId) _ = Change(m, read: true);
        }), true);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.TitleBar.ButtonForegroundColor = Colors.White;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        // Closing the window leaves Mailroom running, its icon in the notification area, so mail keeps coming in and the
        // badge keeps counting. Quit Mailroom on that icon's menu ends it.
        AppWindow.Closing += (s, e) => { if (!quitting) { e.Cancel = true; s.Hide(); } };
        Taskbar.Tray(Win32Interop.GetWindowFromWindowId(AppWindow.Id), Bring, Quit);
        Closed += (_, _) => { cts.Cancel(); Taskbar.TrayGone(); };
        Activated += (_, e) =>
        {
            if (cts.IsCancellationRequested) return; // closing: the window is gone and cannot take a title
            active = e.WindowActivationState != WindowActivationState.Deactivated;
            if (!active) seen = store.Inbox().Select(m => m.Id).ToHashSet();
            Badge();
        };
        Root.Loaded += async (_, _) => await StartAsync();
    }

    async Task StartAsync()
    {
        // 1440 x 900, or 92% of the screen when that is smaller, centred.
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
        var scale = Root.XamlRoot.RasterizationScale;
        int w = (int)Math.Min(1440 * scale, area.Width * 0.92), h = (int)Math.Min(900 * scale, area.Height * 0.92);
        AppWindow.MoveAndResize(new(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        if (seen.Count == 0) seen = store.Inbox().Select(m => m.Id).ToHashSet(); // mail that comes in from now on counts as new until you look
        Refresh();
        // Claude's way in (README: Claude). Each call runs on this window's thread, as a click would.
        var downloads = demo ? Path.Combine(Path.GetTempPath(), "mailroom-demo-downloads") : Path.Combine(Windows.Storage.UserDataPaths.GetDefault().Downloads, "Mailroom");
        _ = new Connector(store, downloads, new(m => OnUi(() => MailContent(m)), (m, a) => OnUi(() => FileData(m, a)),
            (m, read, flag, to) => OnUi(() => Change(m, read, flag, to)), (kind, m, from, fill, send, save) => OnUi(() => Write(kind, m, from, fill, send, save)))).ServeAsync(demo, cts.Token);
        // Files opened last time: their apps have them by now. One still open stays until the next start.
        foreach (var d in Directory.Exists(Path.Combine(Paths.Data, "Opened")) ? Directory.GetDirectories(Path.Combine(Paths.Data, "Opened")) : [])
            try { Directory.Delete(d, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        await Body.EnsureCoreWebView2Async();
        Body.CoreWebView2.Settings.IsScriptEnabled = false;
        // Links open in the browser, only when clicked: a mail's own redirect (meta refresh) is stopped, not followed.
        Body.CoreWebView2.NavigationStarting += (_, e) =>
        {
            if (e.Uri.StartsWith("data:")) pageNav = e.NavigationId;
            else { e.Cancel = true; if (e.IsUserInitiated) OpenOutside(e.Uri); }
        };
        // Only the newest page counts (one cut short by the next reports too). If it failed, the next mail loads a page afresh.
        Body.CoreWebView2.NavigationCompleted += (_, e) =>
        {
            if (e.NavigationId != pageNav) return;
            pageNav = null;
            pageLoading = false;
            if (!e.IsSuccess) pageLook = null;
        };
        Body.CoreWebView2.NewWindowRequested += (_, e) => { e.Handled = true; OpenOutside(e.Uri); };
        Show();

        if (demo)
        {
            StatusText.Text = "Demo mailbox: sample mail stored on this PC, no account signed in";
            // --demo-arrivals: while the window is not in front, a sample message comes in every 2 seconds (for the badge test).
            if (Environment.GetCommandLineArgs().Contains("--demo-arrivals"))
            {
                var timer = DispatcherQueue.CreateTimer();
                timer.Interval = TimeSpan.FromSeconds(2);
                timer.Tick += (_, _) => { if (!active) { store.DemoArrival(); Refresh(); } };
                timer.Start();
            }
            // --demo-imap: Other mail signs in too (for the UI test, against a test server on this PC), its passwords kept in a temp folder.
            if (Environment.GetCommandLineArgs().Contains("--demo-imap")) StartImap(Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mailroom-demo-imap")).FullName);
            return;
        }
        StatusText.Text = store.Accounts().Count == 0 ? "Add an account to start" : "Checking for new mail";
        Ticker();
        gmail = GmailSync.TryCreate(store);
        if (gmail != null)
        {
            gmail.Changed += () => DispatcherQueue.TryEnqueue(Refresh);
            gmail.Status += s => DispatcherQueue.TryEnqueue(() => SyncStatus(s));
            _ = gmail.RunAsync(cts.Token);
        }
        StartImap(null);
        if (GraphSync.ClientId == "") return;
        sync = await GraphSync.CreateAsync(store);
        sync.Changed += () => DispatcherQueue.TryEnqueue(Refresh);
        sync.Status += s => DispatcherQueue.TryEnqueue(() => SyncStatus(s));
        _ = sync.RunAsync(cts.Token);
    }

    void StartImap(string? dir)
    {
        imap = new ImapSync(store, dir);
        imap.Changed += () => DispatcherQueue.TryEnqueue(Refresh);
        imap.Status += s => DispatcherQueue.TryEnqueue(() => SyncStatus(s));
        _ = imap.RunAsync(cts.Token);
    }

    // The status bar's Sync now: every account syncs at once, rather than at its next 5 or 15 s pass. A pass reads every
    // folder, so the one open (Inbox, Spam or any other) is brought up to date with the rest.
    void SyncNow_Click(object sender, RoutedEventArgs e)
    {
        if (demo) { Refresh(); return; }
        gmail?.SyncNow(); imap?.SyncNow(); sync?.SyncNow();
        upToDate = null;
        StatusText.Text = "Syncing now";
    }

    // A sync's news in the status bar. "Up to date at 21:18:07" also says how long ago, counted up each second (Ticker)
    // until other news takes its place.
    void SyncStatus(string s)
    {
        upToDate = s.Contains(": up to date at ") ? s : null;
        upAt = DateTime.Now;
        StatusText.Text = s + Ago();
    }

    string Ago()
    {
        if (upToDate == null) return "";
        var n = (int)(DateTime.Now - upAt).TotalSeconds;
        return n < 60 ? $" ({n} second{(n == 1 ? "" : "s")} ago)" : $" ({n / 60} minute{(n / 60 == 1 ? "" : "s")} ago)";
    }

    // Kept in a field: a timer that only a local holds can be collected, and then it stops (the count stood still without this).
    void Ticker()
    {
        ticker = DispatcherQueue.CreateTimer();
        ticker.Interval = TimeSpan.FromSeconds(1);
        ticker.Tick += (_, _) => { if (upToDate != null && StatusText.Text.StartsWith(upToDate)) StatusText.Text = upToDate + Ago(); };
        ticker.Start();
    }

    static void OpenOutside(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" or "mailto") _ = Launcher.LaunchUriAsync(u);
    }

    static string Num(int n) => n > 0 ? n.ToString() : "";

    void Refresh()
    {
        refreshing = true;
        var accounts = store.Accounts().Select(a => (A: a, Folders: store.Folders(a.Id))).ToList();
        var rows = new List<FolderRow> { new(All, "All inboxes", Num(accounts.SelectMany(x => x.Folders).Where(f => f.Name == "Inbox").Sum(f => f.Unread)), new(0)) };
        foreach (var (a, folders) in accounts)
        {
            var kind = GmailSync.Owns(a) ? "Google" : ImapSync.Owns(a) ? "IMAP" : demo ? "Demo" : "Microsoft 365";
            // An account row: double-click it (or right-click, Collapse) to fold its folders away. Hidden here means collapsed.
            // ▾ or ▸ always, so the name keeps its width (and is not cut shorter) when the account collapses.
            rows.Add(new(null, a.Email, "", new(0, 16, 0, 2), true, kind + (a.Collapsed ? " ▸" : " ▾"), Ui.Dot(a.Id), Account: a.Id, Hidden: a.Collapsed,
                Speak: $"{a.Email}, {kind}{(a.Collapsed ? ", collapsed" : "")}"));
            if (a.Collapsed) continue;
            // No count on Sent Items, as in Outlook: mail there is yours, and one sent to yourself is unread, which looked like mail not sent.
            FolderRow Row(Folder f, int pad) => new(f.Id, f.Name, Num(f.Name == "Sent Items" ? 0 : f.Unread), new(pad, 0, 0, 0), Account: a.Id, Hidden: f.Hidden);
            rows.AddRange(folders.Where(f => !f.Hidden).Select(f => Row(f, 16)));
            // Hidden folders: one closed [hidden] row at the bottom; picking it opens or closes the group.
            var hidden = folders.Where(f => f.Hidden).ToList();
            if (hidden.Count == 0) continue;
            var open = openHidden.Contains(a.Id);
            rows.Add(new($"hidden:{a.Id}", "[hidden]", "", new(16, 0, 0, 0), Kind: open ? "▾" : "▸", Account: a.Id,
                Speak: $"[hidden], {hidden.Count} folder{(hidden.Count == 1 ? "" : "s")}, {(open ? "open" : "closed")}"));
            if (open) rows.AddRange(hidden.Select(f => Row(f, 32)));
        }
        // The open folder has left the pane (its account collapsed, its [hidden] group closed, or it was deleted): back to All
        // inboxes, so the pane always shows what is open.
        if (folderId is null || !rows.Any(r => r.Id == folderId)) folderId = All;
        // Row by row, so a new unread count redraws that one row, not the whole pane.
        Rows.Sync(folderRows, rows.Select(r => new FolderItem(r)).ToList(), i => i.R.Id ?? "account " + i.R.Name, (row, now) => row.Set(now.R));
        FolderList.SelectedItem = folderRows.FirstOrDefault(i => i.R.Id == folderId);
        LiveText.Text = demo ? "Demo mailbox" : $"{accounts.Count} account{(accounts.Count == 1 ? "" : "s")} connected";
        Ui.ManyAccounts = accounts.Count > 1;
        ShowList();
        Badge();
        DrawCalendar();
        refreshing = false;
    }

    // New since you looked: unread Inbox mail that came in while Mailroom was not in front, on the taskbar button and in the
    // window title (what Alt+Tab and the taskbar preview show). Switching to Mailroom clears it.
    void Badge()
    {
        var n = active ? 0 : store.Inbox().Count(m => !m.IsRead && !seen.Contains(m.Id));
        Taskbar.Badge(Win32Interop.GetWindowFromWindowId(AppWindow.Id), n);
        Title = n > 0 ? $"Mailroom ({n} new)" : "Mailroom";
        Taskbar.TrayTip(Title);
    }

    // The window back in front: from the notification area, or when Mailroom is started again.
    public void Bring()
    {
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } p) p.Restore();
        AppWindow.Show();
        Activate();
    }

    public void Quit()
    {
        quitting = true;
        Close();
    }

    void ShowList()
    {
        var q = Search.Text.Trim();
        var view = q != "" ? "?" + q : folderId;
        var items = (q != "" ? store.Search(q) : folderId == All ? store.Inbox() : folderId != null ? store.Messages(folderId) : [])
            .Select(m => pending.TryGetValue(m.Id, out var change) ? change(m) : m).OfType<Msg>().ToList();
        if (view != shownView) onTop.Clear();
        if (unreadFirst)
        {
            onTop.UnionWith(items.Where(m => !m.IsRead).Select(m => m.Id));
            items = items.OrderBy(m => !onTop.Contains(m.Id)).ToList(); // a stable sort: each part stays newest first
        }
        ListTitle.Text = q != "" ? $"Results for \"{q}\"" : FolderList.SelectedItem is FolderItem { R: var r } ? r.Name : "";
        auto = true;
        // Another folder or search starts a fresh list at the top; the same one is updated row by row, so it keeps its scroll position.
        var rows = items.Select(m => new MsgItem(m)).ToList();
        if (view != shownView) { MsgList.ItemsSource = shown = new(rows); openIndex = 0; shownView = view; }
        else Rows.Sync(shown, rows, r => r.M.Id, (row, now) => row.Set(now.M));
        // The open message again (or one whose move failed), or the one that took its place when it was moved away.
        MsgList.SelectedItem = shown.FirstOrDefault(r => r.M.Id == (reopen ?? readId)) ?? shown.ElementAtOrDefault(Math.Min(openIndex, shown.Count - 1));
        reopen = null;
        auto = false;
        if (shown.Count == 0) { readId = null; html = ""; ReadSubject.Text = ""; Show(); }
        Buttons();
    }

    void Order_Click(object sender, RoutedEventArgs e)
    {
        unreadFirst = ReferenceEquals(sender, UnreadButton);
        store.SetPref("order", unreadFirst ? "unread" : "newest");
        OrderLook();
        shownView = null; // sorted afresh, from the top
        ShowList();
    }

    // The chosen order in white, the other grey; a screen reader hears which is chosen.
    void OrderLook()
    {
        foreach (var (b, name, on) in new[] { (NewestButton, "Newest first", !unreadFirst), (UnreadButton, "Unread first", unreadFirst) })
        {
            b.Foreground = new SolidColorBrush(on ? Colors.White : ColorHelper.FromArgb(255, 0x9D, 0x9D, 0x9D));
            b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
            AutomationProperties.SetName(b, name + (on ? ", chosen" : ""));
        }
    }

    void Buttons()
    {
        var m = Picked;
        foreach (var b in new Control[] { DeleteButton, ArchiveButton, MoveButton, FlagButton, ReadButton }) b.IsEnabled = m != null;
        FlagText.Text = m is { IsFlagged: true } ? "Unflag" : "Flag";
        ReadText.Text = m is { IsRead: true } ? "Mark unread" : "Mark read";
    }

    Task<T> OnUi<T>(Func<Task<T>> f)
    {
        var done = new TaskCompletionSource<T>();
        if (!DispatcherQueue.TryEnqueue(async () => { try { done.SetResult(await f()); } catch (Exception e) { done.SetException(e); } }))
            done.SetException(new InvalidOperationException("Mailroom is closing."));
        return done.Task;
    }

    // For Claude: a message's text and files, downloaded if they are not on this PC yet. Reading does not mark it read.
    async Task<(string, List<Attachment>)> MailContent(Msg m)
    {
        var account = store.AccountOf(m.Id);
        var fetch = GmailSync.Owns(account) ? gmail?.BodyAsync(m.Id) : ImapSync.Owns(account) ? imap?.BodyAsync(m.Id) : sync?.BodyAsync(m.Id);
        var html = fetch != null ? await fetch : store.Body(m.Id) ?? "<p>" + WebUtility.HtmlEncode(m.Preview) + "</p>";
        return (html, gmail != null && GmailSync.Owns(account) ? await gmail.FilesAsync(m.Id) : store.Files(m.Id) ?? []);
    }

    async Task<byte[]> FileData(Msg m, Attachment a) => a.Data ?? (ImapSync.Owns(store.AccountOf(m.Id)) ? await imap!.FileAsync(m.Id, a)
        : demo ? await DemoFile(m, a)
        : await (gmail ?? throw new SignInNeededException("Google sign-in is not set up on this PC.")).FileAsync(m.Id, a));

    // The demo's files come down as a server's do, a moment after they are asked for.
    async Task<byte[]> DemoFile(Msg m, Attachment a)
    {
        await Task.Delay(300);
        return store.Files(m.Id)?.FirstOrDefault(f => f.Id == a.Id)?.Data ?? throw new HttpRequestException("That file is no longer on the message.");
    }

    // Shows the change at once, sends it, then shows what got stored. If it fails, the stored state comes back and the status bar
    // says why; so does the answer, null when it went through.
    async Task<string?> Change(Msg m, bool? read = null, bool? flag = null, string? to = null)
    {
        if (!pending.TryAdd(m.Id, x => to != null ? null : x with { IsRead = read ?? x.IsRead, IsFlagged = flag ?? x.IsFlagged }))
            return "A change to that message is still on its way to the server. Try again in a moment.";
        DispatcherQueue.TryEnqueue(ShowList); // not inline: this can run inside the list's own selection change
        try
        {
            if (demo && !ImapSync.Owns(store.AccountOf(m.Id)))
            {
                await Task.Delay(300); // about one server round trip, so the demo behaves like real mail
                if (demoOffline) throw new HttpRequestException("demo started with --demo-offline");
                store.ApplyOne(to ?? m.FolderId, JsonSerializer.Serialize(new Dictionary<string, object>(GraphSync.Patch(read, flag)) { ["id"] = m.Id }));
            }
            else if (GmailSync.Owns(store.AccountOf(m.Id))) await (gmail ?? throw new SignInNeededException("Google sign-in is not set up on this PC.")).ChangeAsync(m, read, flag, to);
            else if (ImapSync.Owns(store.AccountOf(m.Id))) await imap!.ChangeAsync(m, read, flag, to);
            else await (sync ?? throw new SignInNeededException("Microsoft sign-in is not set up on this PC.")).ChangeAsync(m, read, flag, to);
            return null;
        }
        catch (Exception ex)
        {
            StatusText.Text = ex is SignInNeededException ? ex.Message : "That change did not go through: " + ex.Message;
            if (to != null) reopen = m.Id; // it comes back into the list: open it again, not the one that took its place
            return StatusText.Text;
        }
        finally { pending.Remove(m.Id); Refresh(); }
    }

    void Delete_Click(object sender, RoutedEventArgs e) { if (Picked is Msg m) _ = Change(m, to: "deleteditems"); }

    void Archive_Click(object sender, RoutedEventArgs e) { if (Picked is Msg m) _ = Change(m, to: "archive"); }

    void Flag_Click(object sender, RoutedEventArgs e) { if (Picked is Msg m) _ = Change(m, flag: !m.IsFlagged); }

    void Read_Click(object sender, RoutedEventArgs e) { if (Picked is Msg m) _ = Change(m, read: !m.IsRead); }

    void New_Click(object sender, RoutedEventArgs e) => _ = Write(Compose.Kind.New);

    void Reply_Click(object sender, RoutedEventArgs e) => _ = Write(Compose.Kind.Reply);

    void ReplyAll_Click(object sender, RoutedEventArgs e) => _ = Write(Compose.Kind.ReplyAll);

    Voice? voice;

    // A reply drafted in your own voice (Voice.cs), opened in the reply window to check and send. The first time, it asks for
    // the Sonar connector's address and signs in to it in the browser. The demo writes a set reply, and asks nothing.
    async void DraftReply_Click(object sender, RoutedEventArgs e)
    {
        if (Picked is not Msg m) return;
        DraftButton.IsEnabled = false;
        try
        {
            var me = store.AccountOf(m.Id).Email;
            var said = Connector.Text(store.Body(m.Id) ?? WebUtility.HtmlEncode(m.Preview));
            string text;
            if (demo)
            {
                StatusText.Text = "Writing a reply in your voice";
                await Task.Delay(500);
                text = $"Hi {m.Sender.Split(' ')[0]},\n\nThanks for your email about {m.Subject}. [Your answer here]\n\nBest wishes";
            }
            else
            {
                voice ??= new Voice();
                if (Voice.Connector == null && !await AskConnector()) { StatusText.Text = ""; return; }
                if (!voice.SignedIn)
                {
                    StatusText.Text = "Sign in to Sonar in your browser with a connect code from Sonar: My account, Your AI assistant";
                    await voice.SignInAsync(cts.Token);
                }
                StatusText.Text = "Writing a reply in your voice";
                var guide = await voice.GuideAsync(cts.Token);
                try { text = await voice.DraftAsync(guide, me, m.Sender, m.Subject, said, cts.Token); }
                catch (ClaudeSignInException)
                {
                    if (!await AskClaudeToken(voice)) { StatusText.Text = "Draft reply needs Claude Code signed in"; return; }
                    StatusText.Text = "Writing a reply in your voice";
                    text = await voice.DraftAsync(guide, me, m.Sender, m.Subject, said, cts.Token);
                }
            }
            if (await Write(Compose.Kind.Reply, m, fill: d => d with { Html = Connector.Html(text) + d.Html }) is null) StatusText.Text = "Drafted: check it, then Send";
        }
        catch (SignInNeededException ex) { StatusText.Text = ex.Message; }
        catch (OperationCanceledException) { StatusText.Text = "Sonar sign-in timed out: press Draft reply to try again"; }
        catch (Exception ex) { StatusText.Text = "Could not draft a reply: " + ex.Message; GmailSync.Log("draft reply: " + ex); } // offline, Sonar, or Claude not set up
        finally { DraftButton.IsEnabled = true; }
    }

    // Claude Code's sign-in has run out: a long-lived token from `claude setup-token`, kept encrypted for Draft reply alone.
    async Task<bool> AskClaudeToken(Voice v)
    {
        var box = new PasswordBox { Header = "Token" };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = "Sign Claude in for Draft reply", PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 12, Width = 380,
                Children =
                {
                    new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Draft reply uses your Claude login, through Claude Code, and its sign-in has run out. In a terminal, run: claude setup-token. Sign in in the browser it opens, then paste the token it prints here. Mailroom keeps it encrypted, for Draft reply only." },
                    box,
                },
            },
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || box.Password.Trim() == "") return false;
        v.SaveClaudeToken(box.Password);
        return true;
    }

    // The Sonar connector's address, asked once: the one added to Claude as a connector, ending in /mcp.
    async Task<bool> AskConnector()
    {
        var box = new TextBox { Header = "Sonar connector address", PlaceholderText = "https://.../mcp" };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = "Draft replies in your voice", PrimaryButtonText = "Next", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 12, Width = 380,
                Children =
                {
                    new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Mailroom reads how your Sonar AI writes from the Sonar connector, the one you add to Claude. Give its address, then sign in with a connect code from Sonar (My account, Your AI assistant)." },
                    box,
                },
            },
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || !Uri.TryCreate(box.Text.Trim(), UriKind.Absolute, out var u) || u.Scheme != "https") return false;
        Voice.Connector = u.ToString();
        return true;
    }

    void Forward_Click(object sender, RoutedEventArgs e) => _ = Write(Compose.Kind.Forward);

    void Edit_Click(object sender, RoutedEventArgs e) => _ = Write(Compose.Kind.Draft);

    // Double-clicking a draft opens it to finish, as in Outlook; other mail opens on one click already.
    void MsgList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is MsgItem { M: var m } && IsDraft(m)) _ = Write(Compose.Kind.Draft, m);
    }

    bool IsDraft(Msg m) => store.Folders(m.AccountId).Any(f => f.Id == m.FolderId && f.Name == "Drafts");

    // A compose window: empty for New mail (from the open folder's account), answering or forwarding the open message from its
    // account, or the open draft as it was saved. Claude names the message, can pick the account, and fills in the draft, or with
    // send has it sent at once, with save put in Drafts. Returns why not, or null once the window is open or the message is sent or saved.
    async Task<string?> Write(Compose.Kind kind, Msg? m = null, Account? from = null, Func<Draft, Draft>? fill = null, bool send = false, bool save = false)
    {
        var senders = store.Accounts().Where(a => demo || GmailSync.Owns(a) || ImapSync.Owns(a)).ToList();
        if (kind != Compose.Kind.New) m ??= Picked;
        if (kind != Compose.Kind.New && m == null) return "Pick a message first.";
        if (from != null && !senders.Contains(from)) return $"Mailroom cannot send from {from.Email} yet.";
        var account = m != null ? store.AccountOf(m.Id) : from ?? senders.FirstOrDefault(a => store.Folders(a.Id).Any(f => f.Id == folderId)) ?? senders.FirstOrDefault();
        var draft = kind == Compose.Kind.Draft;
        var withFiles = kind == Compose.Kind.Forward || draft;
        Original? o = null;
        if (m != null)
        {
            try
            {
                o = ImapSync.Owns(account!) ? await imap!.OriginalAsync(m, withFiles)
                    : demo ? new($"{m.Sender} <sender@example.com>", "", draft ? store.SentTo(m.Id) : account!.Email, "", m.Subject, m.Received, store.Body(m.Id) ?? "<p>" + WebUtility.HtmlEncode(m.Preview) + "</p>",
                        $"<{m.Id}@demo.example.com>", Files: store.Files(m.Id)?.Select(f => f with { Data = null }).ToList()) // their data comes after, as from a server
                    : GmailSync.Owns(account!) ? await (gmail ?? throw new SignInNeededException("Google sign-in is not set up on this PC.")).OriginalAsync(m, withFiles)
                    : throw new SignInNeededException("Answering Microsoft 365 mail comes with Microsoft 365 sign-in.");
            }
            catch (Exception ex) when (ex is HttpRequestException or SignInNeededException)
            {
                StatusText.Text = ex is SignInNeededException ? ex.Message : "Could not load that message: " + ex.Message;
                return StatusText.Text;
            }
        }
        var d = Compose.Start(kind, account?.Id ?? 0, account?.Email ?? "", o);
        d = fill?.Invoke(d) ?? d;
        // A file's contents come from the message it is on, after the window has opened (or here, before sending or saving at once).
        Func<Attachment, Task<byte[]>> fetch = a => FileData(m!, a);
        if (!send && !save)
        {
            new ComposeWindow(senders, d, draft ? x => SendDraft(x, m!) : Send, x => SaveDraft(x, draft ? m : null), fetch, store.People()) { FromDrafts = draft }.Activate();
            return null;
        }
        if (!senders.Any(s => s.Id == d.AccountId)) return $"Mailroom cannot send from {account?.Email ?? "an account"} yet.";
        if (send && Compose.Check(d) is { } why) return why;
        try
        {
            d = d with { Files = [.. await Task.WhenAll((d.Files ?? []).Select(async f => f with { Data = await fetch(f) }))] };
            await (save ? SaveDraft(d, null) : Send(d));
            return null;
        }
        catch (Exception ex) { return ex is SignInNeededException ? ex.Message : (save ? "Not saved: " : "Not sent: ") + ex.Message; } // whatever went wrong, as the compose window says it
    }

    // Sends one message, or throws with the reason; the compose window keeps the message until this returns.
    async Task Send(Draft d)
    {
        if (ImapSync.Owns(store.Accounts().Single(a => a.Id == d.AccountId))) await imap!.SendAsync(d);
        else if (demo)
        {
            await Task.Delay(300);
            if (demoOffline) throw new HttpRequestException("the demo was started with --demo-offline.");
            store.DemoSent(d);
            Refresh();
            return;
        }
        else await (gmail ?? throw new SignInNeededException("Google sign-in is not set up on this PC.")).SendAsync(d);
        StatusText.Text = "Sent: " + (d.Subject == "" ? "(no subject)" : d.Subject);
    }

    // A draft that was opened and sent leaves Drafts, as in Outlook.
    async Task SendDraft(Draft d, Msg draft)
    {
        await Send(d);
        await LeaveDrafts(draft, "Sent");
    }

    // Saves the message in Drafts on its account, for any mail program there to finish, or throws with the reason; the compose
    // window keeps it until this returns. A draft opened from Drafts is replaced: Gmail updates it in place, other mail moves the
    // old one to Deleted Items once the new one is saved.
    async Task SaveDraft(Draft d, Msg? old)
    {
        var a = store.Accounts().Single(x => x.Id == d.AccountId);
        var same = old != null && store.AccountOf(old.Id).Id == a.Id; // From changed to another account: saved new there, the old one leaves
        if (ImapSync.Owns(a)) await imap!.SaveDraftAsync(d);
        else if (demo)
        {
            await Task.Delay(300);
            if (demoOffline) throw new HttpRequestException("the demo was started with --demo-offline.");
            store.DemoSent(d, "drafts");
        }
        else
        {
            await (gmail ?? throw new SignInNeededException("Google sign-in is not set up on this PC.")).SaveDraftAsync(d, same ? old : null);
            if (same) old = null; // updated in place
        }
        StatusText.Text = "Saved in Drafts: " + (d.Subject == "" ? "(no subject)" : d.Subject);
        if (old != null) await LeaveDrafts(old, "Saved");
        Refresh();
    }

    // A draft sent or saved again leaves Drafts: Gmail deletes it (the sent copy is in Sent Items), other mail moves it to
    // Deleted Items. Should that fail the mail has still gone or been saved, so the window closes and the status bar says so.
    async Task LeaveDrafts(Msg draft, string done)
    {
        try
        {
            if (GmailSync.Owns(store.AccountOf(draft.Id))) { await gmail!.DropDraftAsync(draft); Refresh(); }
            else if (await Change(draft, to: "deleteditems") is { } why) StatusText.Text = $"{done}, but the draft it came from is still in Drafts. " + why;
        }
        catch (Exception ex) when (ex is HttpRequestException or SignInNeededException) { StatusText.Text = $"{done}, but the draft it came from is still in Drafts: " + ex.Message; }
    }

    void MoveMenu_Opening(object sender, object e)
    {
        MoveMenu.Items.Clear();
        if (Picked is not Msg m) return;
        // Drafts, Sent and Starred are not places to move mail to, and Deleted Items is the Delete button.
        foreach (var f in store.Folders(m.AccountId).Where(f => f.Id != m.FolderId && f.Name is not ("Drafts" or "Sent Items" or "Starred" or "Deleted Items")))
        {
            var item = new MenuFlyoutItem { Text = f.Name };
            item.Click += (_, _) => _ = Change(m, to: f.Id);
            MoveMenu.Items.Add(item);
        }
    }

    void FolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing) return;
        if (FolderList.SelectedItem is not FolderItem { R: { Id: { } id } picked })
        {
            // An account name is a heading, not a folder: keep the folder that was open.
            refreshing = true;
            FolderList.SelectedItem = folderRows.FirstOrDefault(i => i.R.Id == folderId);
            refreshing = false;
            return;
        }
        if (id.StartsWith("hidden:"))
        {
            var account = picked.Account;
            if (!openHidden.Remove(account)) openHidden.Add(account);
            DispatcherQueue.TryEnqueue(Refresh); // not inline: the pane is in the middle of its own selection change
            return;
        }
        folderId = id;
        if (Search.Text != "") Search.Text = ""; else ShowList();
    }

    // Right-click (or the menu key) on a folder: Hide folder, or Show folder for one in [hidden]. Inbox stays.
    // On an account: Collapse or Expand, as a double-click does.
    void FolderList_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not FolderItem { R: var row }) return;
        MenuFlyoutItem item;
        if (row.Header) item = new() { Text = row.Hidden ? "Expand" : "Collapse", Icon = new FontIcon { Glyph = row.Hidden ? "\uE70D" : "\uE70E" } };
        else if (row.Id is { } id && id != All && row.Name != "Inbox" && !id.StartsWith("hidden:"))
            item = new() { Text = row.Hidden ? "Show folder" : "Hide folder", Icon = new FontIcon { Glyph = row.Hidden ? "\uE890" : "\uED1A" } };
        else return;
        item.Click += (_, _) =>
        {
            if (row.Header) store.CollapseAccount(row.Account, !row.Hidden);
            else
            {
                store.HideFolder(row.Id!, !row.Hidden);
                if (!row.Hidden && row.Id == folderId) openHidden.Add(row.Account); // hiding the open folder: it stays in view, in [hidden]
            }
            Refresh();
        };
        var menu = new MenuFlyout { Items = { item } };
        var at = (FrameworkElement)e.OriginalSource;
        if (e.TryGetPosition(at, out var p)) menu.ShowAt(at, p); else menu.ShowAt(at);
        e.Handled = true;
    }

    // Double-click an account to collapse or expand its folders.
    void FolderList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not FolderItem { R: { Header: true } row }) return;
        store.CollapseAccount(row.Account, !row.Hidden);
        Refresh();
    }

    void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e) => ShowList();

    async void MsgList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var picked = !auto; // chosen by the person, not put back by a refresh
        Buttons();
        if (MsgList.SelectedIndex >= 0) openIndex = MsgList.SelectedIndex;
        if (Picked is not Msg m || m.Id == readId) return;
        readId = m.Id;
        if (picked && !m.IsRead) _ = Change(m, read: true);
        pics = false;
        LightToggle.IsChecked = false;
        var account = store.AccountOf(m.Id);
        ReadSubject.Text = m.Subject;
        ReadFrom.Text = m.Who;
        ReadInitial.Text = (m.Who == m.Sender ? m.Sender : m.To).FirstOrDefault(char.IsLetterOrDigit).ToString().ToUpperInvariant().Trim('\0');
        ReadIn.Text = "In " + account.Email;
        EditButton.Visibility = IsDraft(m) ? Visibility.Visible : Visibility.Collapsed;
        ReadDate.Text = m.Received.LocalDateTime.ToString("ddd d MMM, HH:mm");
        html = store.Body(m.Id) ?? WebUtility.HtmlEncode(m.Preview);
        senderEmail = m.SenderEmail;
        pics = store.IsTrusted(senderEmail);
        ShowFiles(m, store.Files(m.Id) ?? []);
        Show();
        _ = ShowUnsub(m, account);
        try
        {
            var fetch = GmailSync.Owns(account) ? gmail?.BodyAsync(m.Id) : ImapSync.Owns(account) ? imap?.BodyAsync(m.Id) : sync?.BodyAsync(m.Id);
            if (fetch == null) return;
            var body = await fetch;
            if (readId == m.Id && body != html) { html = body; Show(); }
            if (readId == m.Id && ImapSync.Owns(account)) ShowFiles(m, store.Files(m.Id) ?? []); // listed as the body came down
        }
        catch (Exception ex) when (ex is HttpRequestException or MsalException or SignInNeededException)
        {
            if (readId == m.Id) { html = "<p>This message is not on this PC yet and could not be downloaded: " + WebUtility.HtmlEncode(ex.Message) + "</p>"; Show(); }
            return;
        }
        // Gmail mail whose body was stored before Mailroom kept file lists: one more read, once.
        // ponytail: Microsoft 365 mail shows no files until its sign-in is back; read Graph's attachments list then
        try
        {
            if (gmail != null && GmailSync.Owns(account) && store.Files(m.Id) == null && await gmail.FilesAsync(m.Id) is var files && readId == m.Id) ShowFiles(m, files);
        }
        catch (Exception ex) when (ex is HttpRequestException or SignInNeededException) { } // offline: the list comes next time it opens
        // Gmail mail stored before addresses were kept: look the sender up once, only when there are pictures to decide on.
        if (senderEmail != "" || readId != m.Id || !RemotePic.IsMatch(html) || gmail == null || !GmailSync.Owns(account)) return;
        try
        {
            var from = await gmail.SenderEmailAsync(m);
            if (readId == m.Id && from != "") { senderEmail = from; pics = store.IsTrusted(from); Show(); }
        }
        catch (Exception ex) when (ex is HttpRequestException or SignInNeededException) { } // no address: the picture bar offers Show pictures only
    }

    // Unsubscribe, for mail from a list that says how to leave it. The headers that say so are read once, the first time it opens.
    async Task ShowUnsub(Msg m, Account account)
    {
        var ways = store.Unsub(m.Id);
        UnsubButton.Visibility = Visibility.Collapsed;
        if (ways == null)
        {
            try
            {
                var look = GmailSync.Owns(account) ? gmail?.UnsubAsync(m.Id) : ImapSync.Owns(account) ? imap?.UnsubAsync(m.Id) : sync?.UnsubAsync(m.Id);
                if (look == null) return;
                ways = await look;
            }
            catch (Exception ex) when (ex is HttpRequestException or MsalException or SignInNeededException) { return; } // offline: asked again next time
        }
        if (readId != m.Id || ways == "") return;
        var done = ways == "done";
        UnsubText.Text = done ? "Unsubscribed" : "Unsubscribe";
        AutomationProperties.SetName(UnsubButton, done ? "Unsubscribed from this list" : "Unsubscribe from this list");
        UnsubButton.IsEnabled = !done;
        UnsubButton.Visibility = Visibility.Visible;
    }

    // One click, the way the list asks: in the background (RFC 8058), by an email Mailroom sends, or on the list's web page.
    // It says which before it goes. Microsoft 365 cannot send from Mailroom yet, so its mail skips the email way.
    async void Unsub_Click(object sender, RoutedEventArgs e)
    {
        if (Picked is not Msg m || store.Unsub(m.Id) is not { Length: > 0 } ways || ways == "done") return;
        var account = store.AccountOf(m.Id);
        var sends = demo || GmailSync.Owns(account) || ImapSync.Owns(account);
        if (ways.Split('\n').FirstOrDefault(w => sends || !w.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) is not { } way)
        {
            StatusText.Text = $"This list is left by email, and Mailroom cannot send from {account.Email} yet.";
            return;
        }
        var post = way.StartsWith("POST ");
        var mail = way.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
        var (to, subject, body) = mail ? Unsubscribe.Mailto(way) : ("", "", "");
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = $"Unsubscribe from {m.Sender}?", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            PrimaryButtonText = post || mail ? "Unsubscribe" : "Open the page",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = post ? $"Mailroom asks {new Uri(way[5..]).Host} to stop sending this mail to {account.Email}."
                    : mail ? $"Mailroom sends an email to {to} from {account.Email}, asking to be taken off the list."
                    : $"The list's unsubscribe page on {new Uri(way).Host} opens in your browser.",
            },
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!post && !mail) { _ = Launcher.LaunchUriAsync(new Uri(way)); return; } // the page has the last word, so it is not marked done
        try
        {
            if (post && demo) await Task.Delay(300); // the demo's lists are made up: no request goes out
            else if (post) await Unsubscribe.OneClickAsync(way[5..]);
            else if (await Write(Compose.Kind.New, from: account, send: true, fill: d => d with
                {
                    To = to, Subject = subject == "" ? "Unsubscribe" : subject, Text = body == "" ? "Unsubscribe" : body,
                    Html = "<p>" + WebUtility.HtmlEncode(body == "" ? "Unsubscribe" : body) + "</p>",
                }) is { } why) throw new HttpRequestException(why);
            store.SetUnsub(m.Id, "done");
            StatusText.Text = $"Unsubscribed from {m.Sender}.";
            if (readId == m.Id) _ = ShowUnsub(m, account);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            StatusText.Text = "Could not unsubscribe: " + ex.Message;
        }
    }

    // ponytail: NavigateToString caps at 2 MB; stream big mail through a virtual host when one turns up
    void Show()
    {
        if (Body.CoreWebView2 == null) return; // StartAsync calls this again once the viewer is up; the card stays visible until then
        Card.Visibility = readId != null ? Visibility.Visible : Visibility.Collapsed;
        NoMsg.Visibility = readId != null ? Visibility.Collapsed : Visibility.Visible;
        // ponytail: trust goes by the From address, which a forger can copy; it only ever decides whether pictures load
        var trusted = store.IsTrusted(senderEmail);
        PicBanner.Visibility = RemotePic.IsMatch(html) && (!pics || trusted) ? Visibility.Visible : Visibility.Collapsed;
        PicText.Text = trusted ? $"Pictures are shown because you trust {senderEmail}." : "Pictures in this message are blocked to stop read tracking.";
        ShowPicsButton.Visibility = trusted ? Visibility.Collapsed : Visibility.Visible;
        TrustButton.Content = trusted ? "Stop trusting" : "Always show from this sender";
        TrustButton.Visibility = senderEmail != "" ? Visibility.Visible : Visibility.Collapsed;
        // The next mail is swapped into the page already showing, which is about 150 ms quicker than loading a new page.
        // A new page only when pictures or white change (the picture rule is fixed when a page loads), or the last one is still loading.
        var look = (pics, light: LightToggle.IsChecked == true);
        if (pageLoading || look != pageLook)
        {
            pageLook = look;
            pageLoading = true;
            pageNav = null; // an older page finishing now must not count
            Body.CoreWebView2.NavigateToString(Page(html, look.pics, look.light));
        }
        else _ = Body.CoreWebView2.ExecuteScriptAsync($"var m=document.getElementById('m');m.className={JsonSerializer.Serialize(MailLook.Class(html, look.light))};"
            + $"m.innerHTML={JsonSerializer.Serialize(MailLook.Fit(html, look.light))};scrollTo(0,0)");
    }

    // The open message's files, one button each: click opens, right-click (or the menu key) also offers Save as.
    void ShowFiles(Msg m, List<Attachment> files)
    {
        FilesPanel.Children.Clear();
        foreach (var a in files)
        {
            var b = new Button
            {
                Padding = new(10, 6, 12, 6), Background = new SolidColorBrush(ColorHelper.FromArgb(255, 0x32, 0x32, 0x38)),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children =
                    {
                        new FontIcon { Glyph = "", FontSize = 16, Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0x60, 0xCD, 0xFF)) },
                        new TextBlock { Text = a.Name, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = Files.Size(a.Size), Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xA8, 0xA8, 0xA8)) },
                    },
                },
            };
            AutomationProperties.SetName(b, a.ToString());
            ToolTipService.SetToolTip(b, Files.Runs(a.Name) ? $"{a.Name}: this kind of file can run a program, so Mailroom saves it rather than opening it." : a.Name);
            b.Click += (_, _) => _ = OpenFile(m, a, false);
            var open = new MenuFlyoutItem { Text = "Open", Icon = new FontIcon { Glyph = "" } };
            var save = new MenuFlyoutItem { Text = "Save as", Icon = new FontIcon { Glyph = "" } };
            open.Click += (_, _) => _ = OpenFile(m, a, false);
            save.Click += (_, _) => _ = OpenFile(m, a, true);
            b.ContextFlyout = new MenuFlyout { Items = { open, save } };
            FilesPanel.Children.Add(b);
        }
        FilesBar.Visibility = files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Open writes the file to Mailroom's own folder and hands it to its usual app; a file that can run a program is only saved.
    async Task OpenFile(Msg m, Attachment a, bool saveAs)
    {
        try
        {
            var data = await FileData(m, a);
            var name = Files.SafeName(a.Name);
            if (saveAs || Files.Runs(name))
            {
                var ext = Path.GetExtension(name);
                var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(AppWindow.Id)
                {
                    SuggestedFileName = Path.GetFileNameWithoutExtension(name), SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.Downloads,
                };
                picker.FileTypeChoices.Add(ext == "" ? "File" : ext.TrimStart('.').ToUpperInvariant() + " file", [ext == "" ? "." : ext]);
                if (await picker.PickSaveFileAsync() is not { } picked) return;
                await File.WriteAllBytesAsync(picked.Path, data);
                Files.MarkFromInternet(picked.Path);
                StatusText.Text = (saveAs ? "" : $"{a.Name} can run a program, so Mailroom saved it rather than opening it. ") + "Saved to " + picked.Path;
                return;
            }
            var dir = Path.Combine(Paths.Data, "Opened", Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, name);
            await File.WriteAllBytesAsync(path, data);
            Files.MarkFromInternet(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is HttpRequestException or SignInNeededException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            StatusText.Text = $"Could not {(saveAs ? "save" : "open")} {a.Name}: {ex.Message}";
        }
    }

    void ShowPictures_Click(object sender, RoutedEventArgs e) { pics = true; Show(); }

    // Trust or stop trusting the open message's sender: their pictures load, or are blocked again, at once.
    void Trust_Click(object sender, RoutedEventArgs e)
    {
        pics = !store.IsTrusted(senderEmail);
        store.Trust(senderEmail, pics);
        Show();
    }

    void Light_Click(object sender, RoutedEventArgs e) => Show();

    async void AddGoogle_Click(object sender, RoutedEventArgs e)
    {
        if (gmail == null)
        {
            await new ContentDialog
            {
                XamlRoot = Root.XamlRoot, Title = "Google sign-in is not set up yet", CloseButtonText = "OK",
                Content = "Mailroom needs google-client.json in its data folder before a Google account can sign in. The README says how.",
            }.ShowAsync();
            return;
        }
        StatusText.Text = "Finish signing in to Google in your browser";
        try { await gmail.AddAccountAsync(cts.Token); Refresh(); StatusText.Text = "Signed in, loading mail"; }
        catch (OperationCanceledException) { StatusText.Text = "Google sign-in timed out, try Add account again"; }
        catch (Exception ex) when (ex is SignInNeededException or HttpRequestException) { StatusText.Text = "Google sign-in failed: " + ex.Message; }
    }

    // Other mail: address, password and server, checked by signing in before the box closes; a failure keeps what was typed.
    async void AddImap_Click(object sender, RoutedEventArgs e)
    {
        if (imap is not { } i) return; // the demo mailbox signs in to nothing
        TextBox Field(string header, string hint) => new() { Header = header, PlaceholderText = hint };
        var email = Field("Email address", "you@example.com");
        var password = new PasswordBox { Header = "Password" };
        var server = Field("Mail server", "mail.example.com");
        var name = Field("Your name", "The name people see on mail you send");
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0x8A, 0x80)) };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = "Add other mail (IMAP)", PrimaryButtonText = "Sign in", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 12, Width = 360,
                Children =
                {
                    email, password, server, name,
                    new TextBlock { Text = "Mail is read over IMAP (port 993) and sent over SMTP (port 587) on that server, both encrypted.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 },
                    error,
                },
            },
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var wait = args.GetDeferral();
            try
            {
                if (email.Text.Trim() == "" || password.Password == "" || server.Text.Trim() == "") throw new SignInNeededException("Fill in the email address, password and mail server.");
                error.Text = "Signing in";
                await i.AddAccountAsync(email.Text.Trim(), new(server.Text.Trim(), password.Password, name.Text.Trim()), cts.Token);
            }
            catch (Exception ex) when (ex is SignInNeededException or HttpRequestException or OperationCanceledException) { error.Text = ex.Message; args.Cancel = true; }
            finally { wait.Complete(); }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) { Refresh(); StatusText.Text = "Signed in, loading mail"; }
    }

    async void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sync == null)
        {
            await new ContentDialog
            {
                XamlRoot = Root.XamlRoot, Title = "Sign-in is not set up yet", CloseButtonText = "OK",
                Content = "Mailroom needs its Microsoft app registration before any account can sign in. The README says how.",
            }.ShowAsync();
            return;
        }
        try { await sync.AddAccountAsync(); Refresh(); }
        catch (MsalClientException ex) when (ex.ErrorCode == MsalError.AuthenticationCanceledError) { }
        catch (MsalException ex) { StatusText.Text = "Sign-in failed: " + ex.Message; }
    }
}
