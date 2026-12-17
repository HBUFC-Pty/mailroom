using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace Mailroom;

// One new mail, reply or forward in its own window. The body is an editable page in a WebView2 with its scripts switched
// off, so nothing in quoted mail can run; Mailroom's own formatting commands go in through ExecuteScriptAsync, which
// still works with scripts off. A send that fails leaves everything as typed, and closing with unsent changes asks whether
// to save them in Drafts. Send waits first, with Undo: the window stays, locked, counting down, so the mail can be taken
// back as it was. Files from a message (a forward or a draft) come down while the window is open, ready by Send or Save.
public sealed partial class ComposeWindow : Window
{
    // Seconds a sent mail waits. ponytail: --demo waits 8, time enough for the click test to press Undo on GitHub's slow
    // machines without sitting through 30 for each send
    static readonly int Hold = Environment.GetCommandLineArgs().Contains("--demo") ? 8 : 30;

    // Remote pictures in quoted mail stay blocked here too: the people it goes to load them, this PC does not.
    const string Css = "html{background:#fff;color-scheme:light}body{margin:0;min-height:100vh;box-sizing:border-box;padding:12px 16px;"
        + "font:14px 'Segoe UI',Arial,sans-serif;color:#1b1b1b;outline:none;overflow-wrap:anywhere}";
    static string Page(string html) =>
        "<!DOCTYPE html><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'; font-src data:\">"
        + $"<style>{Css}</style><body contenteditable=\"true\" spellcheck=\"true\">{html}</body>";

    readonly Draft start;
    readonly Func<Draft, Task> send, save;
    readonly Func<Attachment, Task<byte[]>> fetch;
    readonly IReadOnlyList<Person> people;
    readonly List<Attachment> files;
    readonly Dictionary<Attachment, Task<byte[]>> loads = []; // files without their data yet, coming down
    string startHtml = "";
    bool done; // sent, saved or discarded: close without asking
    bool locked; // from Send until it goes or comes back: what is sent is what was there at Send
    TaskCompletionSource<bool>? waiting; // a sent mail's wait: true sends it now, false is Undo
    public bool FromDrafts { get; set; } // a draft opened from Drafts: saving replaces it, discarding leaves it as it was

    // send and save take the message or throw with the reason; fetch gets a file's data from the message it is on.
    // people: who mail goes to, ranked (Store.People), suggested in To, Cc and Bcc.
    public ComposeWindow(IReadOnlyList<Account> senders, Draft start, Func<Draft, Task> send, Func<Draft, Task> save, Func<Attachment, Task<byte[]>> fetch, IReadOnlyList<Person> people)
    {
        this.start = start;
        this.send = send;
        this.save = save;
        this.fetch = fetch;
        this.people = people;
        files = [.. start.Files ?? []];
        foreach (var f in files.Where(f => f.Data == null)) Load(f);
        InitializeComponent();
        foreach (var b in new[] { ToBox, CcBox, BccBox })
        {
            // The list opens when a box is clicked, and follows what is typed. Not on focus alone: the window puts the caret in To
            // itself once the body has loaded, which can be after a click elsewhere, and a list opened then covers the boxes
            // below and takes the next click.
            b.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, _) => Suggest(b)), true); // handled too: the text box marks its taps handled
            b.TextChanged += (_, e) => { if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput) Suggest(b); };
            // That comes once typing pauses (about 150 ms), so an open list also follows each key: a list left showing who matched
            // a few keys ago, or one still closing, takes a click meant for the box below.
            b.Loaded += (_, _) => { if (Inner(b) is { } t) t.TextChanged += (_, _) => { if (b.IsSuggestionListOpen) Suggest(b); }; };
            b.QuerySubmitted += Address_QuerySubmitted;
        }
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Mailroom.ico"));
        AppWindow.TitleBar.ButtonForegroundColor = Colors.White;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        FromBox.ItemsSource = senders;
        FromBox.SelectedItem = senders.FirstOrDefault(a => a.Id == start.AccountId) ?? senders.FirstOrDefault();
        ToBox.Text = start.To;
        CcBox.Text = start.Cc;
        BccBox.Text = start.Bcc;
        SubjectBox.Text = start.Subject;
        Subject_TextChanged(SubjectBox, null!);
        StatusText.Text = senders.Count == 0 ? "Add a Gmail or other mail (IMAP) account to send mail." : "";
        SendButton.IsEnabled = senders.Count > 0;
        ShowFiles();
        // Closing a mail that is waiting to go sends it now.
        AppWindow.Closing += (s, e) => { if (!done) { e.Cancel = true; if (waiting != null) waiting.TrySetResult(true); else _ = TryClose(); } };
        Root.Loaded += async (_, _) => await StartAsync();
    }

    async Task StartAsync()
    {
        var scale = Root.XamlRoot.RasterizationScale;
        AppWindow.Resize(new((int)(900 * scale), (int)(780 * scale)));
        await Body.EnsureCoreWebView2Async();
        var w = Body.CoreWebView2;
        w.Settings.IsScriptEnabled = false;
        // A link in the text is for the reader, not for here. A file dropped on the body comes as a visit to it: attach it instead.
        // ponytail: the body passes on only the first of several dropped files; dropping on the boxes above takes them all
        w.NavigationStarting += (s, e) =>
        {
            if (e.Uri.StartsWith("data:")) return;
            e.Cancel = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && u.IsFile) _ = Add([u.LocalPath]);
        };
        w.NewWindowRequested += (_, e) => e.Handled = true;
        var loaded = new TaskCompletionSource();
        w.NavigationCompleted += (_, _) => loaded.TrySetResult();
        w.NavigateToString(Page(start.Html));
        await loaded.Task;
        startHtml = await Html();
        if (start.To == "") ToBox.Focus(FocusState.Programmatic);
        else
        {
            // A reply starts in the empty line above the original.
            await Js("document.body.focus();getSelection().collapse(document.body.firstChild||document.body,0)");
            Body.Focus(FocusState.Programmatic);
        }
    }

    async Task<string> Js(string script) => await Body.CoreWebView2.ExecuteScriptAsync(script);

    async Task<string> Html() => Body.CoreWebView2 == null ? startHtml : JsonSerializer.Deserialize<string>(await Js("document.body.innerHTML")) ?? "";

    async void Format(string command, string? value = null)
    {
        if (Body.CoreWebView2 == null) return;
        await Js($"document.body.focus();document.execCommand({JsonSerializer.Serialize(command)},false,{JsonSerializer.Serialize(value)})");
        Body.Focus(FocusState.Programmatic);
    }

    void Bold_Click(object sender, RoutedEventArgs e) => Format("bold");
    void Italic_Click(object sender, RoutedEventArgs e) => Format("italic");
    void Underline_Click(object sender, RoutedEventArgs e) => Format("underline");
    void Bullets_Click(object sender, RoutedEventArgs e) => Format("insertUnorderedList");
    void Numbers_Click(object sender, RoutedEventArgs e) => Format("insertOrderedList");

    void AddLink_Click(object sender, RoutedEventArgs e)
    {
        var url = LinkBox.Text.Trim();
        LinkFlyout.Hide();
        if (url == "") return;
        if (!url.Contains(':')) url = (url.Contains('@') ? "mailto:" : "https://") + url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" or "mailto") Format("createLink", u.AbsoluteUri);
        else StatusText.Text = "That is not a web or email address.";
        LinkBox.Text = "";
    }

    async void Attach_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id) { SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        await Add((await picker.PickMultipleFilesAsync()).Select(f => f.Path));
    }

    void Root_DragOver(object sender, DragEventArgs e)
    {
        if (locked || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Attach";
    }

    async void Root_Drop(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems)) await Add((await e.DataView.GetStorageItemsAsync()).Select(i => i.Path));
    }

    // Reads each file now, so what is sent is what was attached. Folders are skipped, and so is anything that would take the
    // message past what Mailroom sends (Gmail's limit, which the Sonar mail server also allows).
    async Task Add(IEnumerable<string> paths)
    {
        if (locked) return; // a file dropped on the body while the mail waits
        var skipped = new List<string>();
        foreach (var p in paths)
        {
            var name = Path.GetFileName(p);
            try
            {
                if (!File.Exists(p)) { skipped.Add($"{name} is a folder"); continue; }
                if (files.Sum(f => f.Size) + new FileInfo(p).Length > Files.MaxSend) { skipped.Add($"{name} would take the files past {Files.Size(Files.MaxSend)}, the most Mailroom sends"); continue; }
                var data = await File.ReadAllBytesAsync(p);
                files.Add(new($"{files.Count + 1}", name, Files.TypeOf(name), data.Length, data));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped.Add($"{name} could not be read ({ex.Message})"); }
        }
        StatusText.Text = skipped.Count > 0 ? "Not attached: " + string.Join("; ", skipped) + "." : "";
        ShowFiles();
    }

    void ShowFiles()
    {
        FilesPanel.Children.Clear();
        foreach (var a in files)
        {
            var remove = new Button
            {
                Content = new FontIcon { Glyph = "", FontSize = 10 }, Padding = new(6), MinWidth = 0, MinHeight = 0, Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new(0),
            };
            AutomationProperties.SetName(remove, "Remove " + a.Name);
            ToolTipService.SetToolTip(remove, "Remove");
            remove.Click += (_, _) => { files.Remove(a); ShowFiles(); };
            FilesPanel.Children.Add(new Border
            {
                Padding = new(10, 2, 2, 2), CornerRadius = new(4), Background = new SolidColorBrush(ColorHelper.FromArgb(255, 0x32, 0x32, 0x38)),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children =
                    {
                        new FontIcon { Glyph = "", FontSize = 14, Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0x60, 0xCD, 0xFF)), VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = a.Name, MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = Files.Size(a.Size), Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xA8, 0xA8, 0xA8)), VerticalAlignment = VerticalAlignment.Center },
                        remove,
                    },
                },
            });
        }
        FilesBar.Visibility = files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // The people to suggest for what is being typed in an address box; none closes its list.
    void Suggest(AutoSuggestBox b)
    {
        var list = Compose.Suggest(people, b.Text);
        b.ItemsSource = list;
        b.IsSuggestionListOpen = list.Count > 0;
    }

    // A suggestion clicked, or Enter, which takes the one picked with the arrow keys or else the first: it goes in place of the
    // address being typed, and the caret after it. Ctrl+Enter with no suggestion picked is Send here too.
    void Address_QuerySubmitted(AutoSuggestBox b, AutoSuggestBoxQuerySubmittedEventArgs e)
    {
        if (e.ChosenSuggestion == null && InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down)) { Send_Click(b, null!); return; }
        if ((e.ChosenSuggestion ?? (b.ItemsSource as List<Person>)?.FirstOrDefault()) is not Person p) return;
        b.Text = Compose.Pick(b.Text, p);
        b.ItemsSource = new List<Person>();
        b.IsSuggestionListOpen = false;
        if (Inner(b) is { } t) t.Select(t.Text.Length, 0);
    }

    // The text box inside an address box.
    static TextBox? Inner(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if ((c as TextBox ?? Inner(c)) is { } t) return t;
        }
        return null;
    }

    void Subject_TextChanged(object sender, TextChangedEventArgs e) =>
        Title = TitleBar.Title = SubjectBox.Text.Trim() is { Length: > 0 } s ? s : "New message";

    void SendKey_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; Send_Click(sender, null!); }

    async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (!SendButton.IsEnabled || FromBox.SelectedItem is not Account from) return;
        int count;
        try { count = new[] { ToBox, CcBox, BccBox }.Sum(b => Compose.Parse(b.Text).Count); }
        catch (FormatException) { StatusText.Text = "Check the addresses: each one looks like name@example.com, with ; between them."; return; }
        if (count == 0) { StatusText.Text = "Add who it goes to in To."; ToBox.Focus(FocusState.Programmatic); return; }
        if (files.Sum(f => f.Size) > Files.MaxSend) { StatusText.Text = $"The files come to {Files.Size(files.Sum(f => f.Size))}; Mailroom sends up to {Files.Size(Files.MaxSend)}. Remove some, then Send."; return; }
        if (SubjectBox.Text.Trim() == "" && await Ask("Send without a subject?", "This message has no subject.", "Send") != ContentDialogResult.Primary) return;
        Lock(true);
        try
        {
            var mail = await Mail(from);
            var ready = Ready(); // files still coming down get the wait to finish
            waiting = new();
            UndoButton.Visibility = Visibility.Visible;
            UndoButton.Focus(FocusState.Programmatic);
            for (var s = Hold; s > 0 && !waiting.Task.IsCompleted; s--)
            {
                StatusText.Text = $"Sending in {s} s";
                await Task.WhenAny(waiting.Task, Task.Delay(1000));
            }
            var go = !waiting.Task.IsCompleted || waiting.Task.Result;
            waiting = null;
            UndoButton.Visibility = Visibility.Collapsed;
            if (!go)
            {
                Lock(false);
                StatusText.Text = "Not sent. Change anything you like, then Send.";
                return;
            }
            StatusText.Text = "Sending";
            await send(mail with { Files = await ready });
            done = true;
            Close();
        }
        catch (Exception ex)
        {
            // Whatever went wrong, the message stays as typed.
            StatusText.Text = ex is SignInNeededException ? ex.Message : "Not sent: " + ex.Message + " Your message is still here, so you can try Send again.";
            Lock(false);
        }
    }

    void Undo_Click(object sender, RoutedEventArgs e) => waiting?.TrySetResult(false);

    // The message as the window has it now; files may still be without their data (Ready).
    async Task<Draft> Mail(Account from) => start with
    {
        AccountId = from.Id, To = ToBox.Text, Cc = CcBox.Text, Bcc = BccBox.Text, Subject = SubjectBox.Text.Trim(), Files = [.. files],
        Text = JsonSerializer.Deserialize<string>(await Js("document.body.innerText")) ?? "", Html = Compose.Page(await Html()),
    };

    // A file's data, coming down since the window opened; one that failed is asked for again.
    Task<byte[]> Load(Attachment a) => loads.TryGetValue(a, out var t) && !t.IsFaulted && !t.IsCanceled ? t : loads[a] = fetch(a);

    // The files with their data, once those still coming down are here.
    async Task<List<Attachment>> Ready() => [.. await Task.WhenAll(files.ToList().Select(async f => f.Data != null ? f : f with { Data = await Load(f) }))];

    // Nothing in the window changes from Send until the mail goes or comes back (Undo, or a send that failed).
    void Lock(bool on)
    {
        locked = on;
        foreach (var c in Tools.Children.Concat(Fields.Children).OfType<Control>()) c.IsEnabled = !on;
        if (Body.CoreWebView2 != null) _ = Js($"document.body.contentEditable='{(on ? "false" : "true")}'");
    }

    async void Discard_Click(object sender, RoutedEventArgs e) => await TryClose(discard: true);

    // Closing with changes asks first. Discard asks only to let them go (a draft from Drafts stays as it was); closing the
    // window offers to save them in Drafts, as Outlook does.
    async Task TryClose(bool discard = false)
    {
        if (locked) return; // sending or saving: it closes itself once that is done
        var changed = ToBox.Text != start.To || CcBox.Text != start.Cc || BccBox.Text != start.Bcc || SubjectBox.Text != start.Subject
            || !files.SequenceEqual(start.Files ?? []) || await Html() != startHtml;
        if (changed)
        {
            var answer = discard
                ? (FromDrafts ? await Ask("Discard your changes?", "The draft stays in Drafts as it was.", "Discard changes")
                    : await Ask("Discard this message?", "It has not been sent or saved.", "Discard"))
                : FromDrafts ? await Ask("Save your changes to this draft?", "Save puts this version in Drafts in place of the one you opened.", "Save", "Discard changes")
                : await Ask("Save this message in Drafts?", "You can finish and send it later, from here or from any other mail app on this account.", "Save", "Discard");
            if (answer == ContentDialogResult.None) return;
            if (answer == ContentDialogResult.Primary && !discard && !await Save()) return;
        }
        done = true;
        Close();
    }

    // Saves the message in Drafts; false, with the reason shown, if it could not be.
    async Task<bool> Save()
    {
        if (FromBox.SelectedItem is not Account from) { StatusText.Text = "Add a Gmail or other mail (IMAP) account to save drafts."; return false; }
        Lock(true);
        StatusText.Text = "Saving in Drafts";
        try
        {
            await save(await Mail(from) with { Files = await Ready() });
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = ex is SignInNeededException ? ex.Message : "Not saved: " + ex.Message + " Your message is still here.";
            Lock(false);
            return false;
        }
    }

    bool asking; // one question at a time: a second dialog would throw

    // A question with up to two answers besides Keep writing (ContentDialogResult.None).
    async Task<ContentDialogResult> Ask(string title, string text, string yes, string? no = null)
    {
        if (asking) return ContentDialogResult.None;
        asking = true;
        try
        {
            return await new ContentDialog
            {
                XamlRoot = Root.XamlRoot, Title = title, Content = text, PrimaryButtonText = yes, SecondaryButtonText = no ?? "", CloseButtonText = "Keep writing",
                DefaultButton = no == null ? ContentDialogButton.Close : ContentDialogButton.Primary,
            }.ShowAsync();
        }
        finally { asking = false; }
    }
}
