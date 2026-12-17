using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Mailroom;

// The calendar, in place of the mail panes: a month at a time, as a list of cards, one for each day with something on:
// every account's Google calendars and tasks due, in the account's colour. Beside it the To do list: tasks with no date and
// flagged mail. Drawn afresh from the store each time.
public sealed partial class MainWindow
{
    static readonly SolidColorBrush Dim = new(ColorHelper.FromArgb(255, 0x9D, 0x9D, 0x9D)), Accent = new(ColorHelper.FromArgb(255, 0x60, 0xCD, 0xFF)),
        Cell = new(ColorHelper.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    bool calendarOn;
    DateTime calMonth = DateTime.Today;

    void Mail_Click(object sender, RoutedEventArgs e) => ShowCalendar(false);

    void Calendar_Click(object sender, RoutedEventArgs e) => ShowCalendar(true);

    void ShowCalendar(bool on)
    {
        calendarOn = on;
        foreach (var pane in new UIElement[] { MailBar, FolderPane, ListPane, ReadPane }) pane.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        CalendarPane.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        SolidColorBrush lit = new(ColorHelper.FromArgb(0x2E, 0x60, 0xCD, 0xFF)), off = new(Colors.Transparent), white = new(Colors.White);
        (CalendarRail.Background, CalendarRail.Foreground, MailRail.Background, MailRail.Foreground) = on ? (lit, Accent, off, white) : (off, white, lit, Accent);
        DrawCalendar();
    }

    void CalToday_Click(object sender, RoutedEventArgs e) { calMonth = DateTime.Today; DrawCalendar(); }

    void CalPrevious_Click(object sender, RoutedEventArgs e) { calMonth = calMonth.AddMonths(-1); DrawCalendar(); }

    void CalNext_Click(object sender, RoutedEventArgs e) { calMonth = calMonth.AddMonths(1); DrawCalendar(); }

    void DrawCalendar()
    {
        if (!calendarOn) return;
        var first = new DateTime(calMonth.Year, calMonth.Month, 1);
        var tasks = store.Tasks();
        var days = Cal.Month(first, store.Events(first, first.AddMonths(1)), tasks);
        CalTitle.Text = first.ToString("MMMM yyyy");
        CalBody.Children.Clear();
        var list = new StackPanel { Spacing = 8, Padding = new(0, 0, 12, 0) };
        foreach (var (day, events, due) in days) list.Children.Add(DayCard(day, events, due));
        if (days.Count == 0) list.Children.Add(new TextBlock { Text = $"Nothing on the calendar in {first:MMMM}.", FontSize = 14, Foreground = Dim, Margin = new(4, 8, 0, 0) });
        var scroll = new ScrollViewer { Content = list };
        // This month opens at today, or the next day with something on; earlier days are a scroll up.
        if (list.Children.OfType<Border>().FirstOrDefault(b => (DateTime)b.Tag >= DateTime.Today) is { } next && first.Month == DateTime.Today.Month && first.Year == DateTime.Today.Year)
            scroll.Loaded += (_, _) => next.StartBringIntoView(new() { VerticalAlignmentRatio = 0, AnimationDesired = false });
        CalBody.Children.Add(scroll);

        CalTrouble.Children.Clear();
        if (gmail != null)
            foreach (var (email, why) in gmail.CalendarTrouble)
                CalTrouble.Children.Add(new TextBlock { Text = $"{email}: {why}", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0x8A, 0x80)) });
        TaskList.Items.Clear();
        foreach (var t in tasks.Where(t => t.Due == null)) TaskList.Items.Add(ToDo(t));
    }

    // A day's card: its date, then each event (time, title, place) and each task due, in its account's colour.
    Border DayCard(DateTime day, List<CalEvent> events, List<TaskItem> due)
    {
        var today = day == DateTime.Today;
        var card = new StackPanel { Spacing = 2 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new(0, 0, 0, 4) };
        head.Children.Add(new TextBlock { Text = day.ToString("dddd d MMMM"), FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = today ? Accent : new SolidColorBrush(Colors.White) });
        if (today) head.Children.Add(new TextBlock { Text = "Today", FontSize = 12, Foreground = Accent, VerticalAlignment = VerticalAlignment.Center });
        card.Children.Add(head);
        foreach (var e in events) card.Children.Add(Line(e.AccountId, Span(e, day), e.Title, e.Location, $"{e.Title}, {Span(e, day)}{(e.Location != "" ? ", " + e.Location : "")}, {e.Calendar}"));
        foreach (var t in due) card.Children.Add(Line(t.AccountId, "To do", t.Title, t.Detail.Split('\n')[0], $"To do: {t.Title}, due {day:ddd d MMM}", true));
        return new Border
        {
            Child = card, Padding = new(14, 10, 14, 10), CornerRadius = new(8), Background = Cell, Tag = day,
            BorderBrush = Accent, BorderThickness = new(today ? 1 : 0),
        };
    }

    // When an event is on this day: all day, its times, or where it runs on from the day before or into the next.
    static string Span(CalEvent e, DateTime day) => e.AllDay ? "all day"
        : $"{(e.Start < day ? "from before" : e.Start.ToString("HH:mm"))} to {(e.End > day.AddDays(1) ? "after" : e.End.ToString("HH:mm"))}";

    // One line of a day's card: a bar in the account's colour, the time, then the title with its place (or a task's note) under it.
    // ponytail: clicking one does nothing yet; editing comes next
    static Button Line(long accountId, string when, string title, string under, string name, bool task = false)
    {
        var colour = ((SolidColorBrush)Ui.Dot(accountId)).Color;
        var row = new Grid { ColumnDefinitions = { new() { Width = new(116) }, new() { Width = new(1, GridUnitType.Star) } } };
        Put(row, new TextBlock { Text = when, FontSize = 13, Foreground = Dim, Margin = new(0, 1, 0, 0) }, 0, 0);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = task ? FontWeights.Normal : FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (under != "") text.Children.Add(new TextBlock { Text = under, FontSize = 12, Foreground = Dim, TextTrimming = TextTrimming.CharacterEllipsis });
        Put(row, text, 0, 1);
        var b = new Button
        {
            Content = row, Padding = new(10, 6, 8, 6), MinHeight = 0, CornerRadius = new(4), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = task ? new SolidColorBrush(Colors.Transparent) : new SolidColorBrush(colour) { Opacity = 0.18 }, BorderBrush = new SolidColorBrush(colour),
            BorderThickness = task ? new(1) : new(3, 0, 0, 0),
        };
        AutomationProperties.SetName(b, name);
        ToolTipService.SetToolTip(b, under != "" ? $"{title}\n{when}\n{under}" : $"{title}\n{when}");
        return b;
    }

    static void Put(Grid g, FrameworkElement e, int row, int column)
    {
        Grid.SetRow(e, row);
        Grid.SetColumn(e, column);
        g.Children.Add(e);
    }

    // A row of the To do list: a task with no date, or flagged mail, which opens in Mail when picked.
    static ListViewItem ToDo(TaskItem t)
    {
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = t.Title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
        var detail = t.Mail ? "Flagged mail from " + t.Detail : t.Detail.Split('\n')[0];
        if (detail != "") text.Children.Add(new TextBlock { Text = detail, FontSize = 12, Foreground = Dim, TextTrimming = TextTrimming.CharacterEllipsis });
        var row = new Grid { ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new(1, GridUnitType.Star) } }, ColumnSpacing = 10, Padding = new(0, 6, 0, 6), Tag = t };
        Put(row, t.Mail ? (FrameworkElement)new FontIcon { Glyph = "", FontSize = 12, Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0x8A, 0x80)) }
            : new Ellipse { Width = 8, Height = 8, Fill = Ui.Dot(t.AccountId), VerticalAlignment = VerticalAlignment.Center }, 0, 0);
        Put(row, text, 0, 1);
        var item = new ListViewItem { Content = row, Tag = t };
        AutomationProperties.SetName(item, t.Mail ? $"{t.Title}, flagged mail from {t.Detail}" : $"{t.Title}, to do{(detail != "" ? ", " + detail : "")}");
        return item;
    }

    // Flagged mail opens in Mail, in its folder when that is in the folder pane, otherwise in All inboxes.
    // ponytail: a Google task does nothing when picked yet; editing comes next
    void TaskList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if ((e.ClickedItem as FrameworkElement)?.Tag is not TaskItem { Mail: true } t || store.Message(t.Id) is not { } m) return;
        ShowCalendar(false);
        folderId = m.FolderId;
        reopen = m.Id;
        if (Search.Text != "") Search.Text = "";
        Refresh();
    }
}
