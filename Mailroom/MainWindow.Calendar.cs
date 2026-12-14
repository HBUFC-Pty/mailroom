using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Mailroom;

// The calendar, in place of the mail panes: every account's Google calendars and tasks on their days, in the account's
// colour, and beside them the To do list: tasks with no date and flagged mail. Drawn afresh from the store each time.
public sealed partial class MainWindow
{
    const double Hour = 48; // the height of an hour in the day and week views
    static readonly DayOfWeek FirstDay = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
    static readonly SolidColorBrush Dim = new(ColorHelper.FromArgb(255, 0x9D, 0x9D, 0x9D)), Accent = new(ColorHelper.FromArgb(255, 0x60, 0xCD, 0xFF)),
        Rule = new(ColorHelper.FromArgb(0x24, 0xFF, 0xFF, 0xFF)), Cell = new(ColorHelper.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    bool calendarOn;
    string calView = "Week";
    DateTime calDay = DateTime.Today;
    double calScroll = 7 * Hour; // the hours start scrolled to 07:00, then stay wherever they are left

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

    void CalViews_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs e) { calView = sender.SelectedItem?.Text ?? "Week"; DrawCalendar(); }

    void CalToday_Click(object sender, RoutedEventArgs e) { calDay = DateTime.Today; DrawCalendar(); }

    void CalPrevious_Click(object sender, RoutedEventArgs e) => Step(-1);

    void CalNext_Click(object sender, RoutedEventArgs e) => Step(1);

    void Step(int n)
    {
        calDay = calView switch { "Day" => calDay.AddDays(n), "Month" => calDay.AddMonths(n), _ => calDay.AddDays(7 * n) };
        DrawCalendar();
    }

    void DrawCalendar()
    {
        if (!calendarOn) return;
        var (from, days) = Cal.Range(calView, calDay, FirstDay);
        var last = from.AddDays(days - 1);
        var events = store.Events(from, from.AddDays(days));
        var tasks = store.Tasks();
        CalTitle.Text = calView switch
        {
            "Day" => calDay.ToString("dddd d MMMM yyyy"),
            "Month" => calDay.ToString("MMMM yyyy"),
            _ => from.Month == last.Month ? $"{from:%d} to {last:d MMMM yyyy}" : from.Year == last.Year ? $"{from:d MMMM} to {last:d MMMM yyyy}" : $"{from:d MMMM yyyy} to {last:d MMMM yyyy}",
        };
        CalBody.Children.Clear();
        CalBody.Children.Add(calView == "Month" ? Month(from, events, tasks) : Days(from, days, events, tasks));

        CalTrouble.Children.Clear();
        if (gmail != null)
            foreach (var (email, why) in gmail.CalendarTrouble)
                CalTrouble.Children.Add(new TextBlock { Text = $"{email}: {why}", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 0xFF, 0x8A, 0x80)) });
        TaskList.Items.Clear();
        foreach (var t in tasks.Where(t => t.Due == null)) TaskList.Items.Add(ToDo(t));
    }

    // Six weeks of days, each with its first three events and tasks and how many more there are. A day's number opens that day.
    // ponytail: three a day whatever the window's height; fit as many as the cell holds if three is too few
    Grid Month(DateTime from, List<CalEvent> events, List<TaskItem> tasks)
    {
        var g = Columns(7, false);
        g.RowSpacing = 4;
        g.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (int r = 0; r < 6; r++) g.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        for (int c = 0; c < 7; c++) Put(g, new TextBlock { Text = from.AddDays(c).ToString("ddd"), FontSize = 12, Foreground = Dim, Margin = new(4, 0, 0, 0) }, 0, c);
        for (int i = 0; i < 42; i++)
        {
            var day = from.AddDays(i);
            var cell = new StackPanel { Spacing = 2 };
            var number = Flat(day.Day.ToString(), day.ToString("dddd d MMMM"));
            number.Foreground = day == DateTime.Today ? Accent : day.Month == calDay.Month ? new SolidColorBrush(Colors.White) : Dim;
            number.FontWeight = day == DateTime.Today ? FontWeights.Bold : FontWeights.Normal;
            number.Click += (_, _) => { calDay = day; CalViews.SelectedItem = CalViews.Items[0]; };
            cell.Children.Add(number);
            var on = events.Where(e => e.Start < day.AddDays(1) && e.End > day).OrderBy(e => !e.AllDay).ThenBy(e => e.Start).Select(e => Chip(e, false))
                .Concat(tasks.Where(t => t.Due == day).Select(Due)).ToList();
            foreach (var x in on.Take(3)) cell.Children.Add(x);
            if (on.Count > 3) cell.Children.Add(new TextBlock { Text = $"{on.Count - 3} more", FontSize = 11, Foreground = Dim, Margin = new(6, 0, 0, 0) });
            Put(g, new Border { Child = cell, Padding = new(2), CornerRadius = new(4), Background = Cell, BorderBrush = Accent, BorderThickness = new(day == DateTime.Today ? 1 : 0) }, 1 + i / 7, i % 7);
        }
        return g;
    }

    // One day or seven: their names, a strip for all-day events and tasks due, then the hours, events placed by time,
    // side by side where they overlap.
    Grid Days(DateTime from, int days, List<CalEvent> events, List<TaskItem> tasks)
    {
        Grid head = Columns(days, true), strip = Columns(days, true), hours = Columns(days, true);
        for (int h = 0; h < 24; h++)
        {
            hours.RowDefinitions.Add(new() { Height = new(Hour) });
            var line = new Border { BorderBrush = Rule, BorderThickness = new(0, 1, 0, 0) };
            Grid.SetColumnSpan(line, days + 1);
            Put(hours, line, h, 0);
            Put(hours, new TextBlock { Text = $"{h:00}:00", FontSize = 11, Foreground = Dim, Margin = new(0, 2, 0, 0) }, h, 0);
        }
        for (int d = 0; d < days; d++)
        {
            var day = from.AddDays(d);
            var next = day.AddDays(1);
            var today = day == DateTime.Today;
            Put(head, new TextBlock { Text = day.ToString("ddd d"), FontSize = 13, FontWeight = today ? FontWeights.Bold : FontWeights.SemiBold, Foreground = today ? Accent : new SolidColorBrush(Colors.White), Margin = new(4, 0, 0, 4) }, 0, d + 1);
            var top = new StackPanel { Spacing = 2, Margin = new(0, 0, 0, 4) };
            foreach (var e in events.Where(e => e.AllDay && e.Start < next && e.End > day)) top.Children.Add(Chip(e, false));
            foreach (var t in tasks.Where(t => t.Due == day)) top.Children.Add(Due(t));
            Put(strip, top, 0, d + 1);

            var timed = events.Where(e => !e.AllDay && e.Start < next && e.End > day).ToList();
            var (lane, lanes) = Cal.Lanes(timed);
            var column = new Grid();
            for (int l = 0; l < lanes; l++) column.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            foreach (var e in timed)
            {
                DateTime s = e.Start < day ? day : e.Start, end = e.End > next ? next : e.End;
                var chip = Chip(e, true);
                chip.VerticalAlignment = VerticalAlignment.Top;
                chip.Margin = new(0, (s - day).TotalHours * Hour + 1, 2, 0);
                chip.Height = Math.Max((end - s).TotalHours * Hour - 2, 20);
                Grid.SetColumn(chip, lane[e]);
                column.Children.Add(chip);
            }
            Grid.SetRowSpan(column, 24);
            Put(hours, column, 0, d + 1);
        }
        var scroll = new ScrollViewer { Content = hours };
        scroll.Loaded += (_, _) => scroll.ChangeView(null, calScroll, null, true);
        scroll.ViewChanged += (_, e) => { if (!e.IsIntermediate) calScroll = scroll.VerticalOffset; };
        var g = new Grid { RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = new(1, GridUnitType.Star) } } };
        Put(g, head, 0, 0);
        Put(g, strip, 1, 0);
        Put(g, scroll, 2, 0);
        return g;
    }

    // A grid of day columns, after a column for the hours when there is one.
    static Grid Columns(int days, bool hours)
    {
        var g = new Grid { ColumnSpacing = 4 };
        if (hours) g.ColumnDefinitions.Add(new() { Width = new(48) });
        for (int d = 0; d < days; d++) g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        return g;
    }

    static void Put(Grid g, FrameworkElement e, int row, int column)
    {
        Grid.SetRow(e, row);
        Grid.SetColumn(e, column);
        g.Children.Add(e);
    }

    static Button Flat(string text, string name)
    {
        var b = new Button
        {
            Content = text, Padding = new(6, 1, 6, 1), MinHeight = 0, MinWidth = 0, Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new(0),
            HorizontalAlignment = HorizontalAlignment.Left, FontSize = 12,
        };
        AutomationProperties.SetName(b, name);
        return b;
    }

    // An event in its account's colour; tall in the hours, with its time and place under the title.
    // ponytail: clicking one does nothing yet; editing comes next
    static Button Chip(CalEvent e, bool tall)
    {
        var colour = ((SolidColorBrush)Ui.Dot(e.AccountId)).Color;
        var where = e.Location != "" ? ", " + e.Location : "";
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = tall || e.AllDay ? e.Title : $"{e.Start:HH:mm} {e.Title}", FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (tall) text.Children.Add(new TextBlock { Text = e.When + where, FontSize = 11, Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis });
        var b = new Button
        {
            Content = text, Padding = new(6, 2, 4, 2), MinHeight = 0, MinWidth = 0, CornerRadius = new(4), FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(colour) { Opacity = 0.28 }, BorderBrush = new SolidColorBrush(colour), BorderThickness = new(3, 0, 0, 0),
        };
        var day = e.AllDay && e.End > e.Start.AddDays(1) ? $"{e.Start:ddd d MMM} to {e.End.AddDays(-1):ddd d MMM}" : $"{e.Start:ddd d MMM}";
        AutomationProperties.SetName(b, $"{e.Title}, {day}, {e.When}{where}, {e.Calendar}");
        ToolTipService.SetToolTip(b, $"{e.Title}\n{day}, {e.When}{(e.Location != "" ? "\n" + e.Location : "")}\n{e.Calendar}");
        return b;
    }

    // A task on the day it is due.
    static Button Due(TaskItem t)
    {
        var b = Chip(new(t.Id, t.AccountId, "", t.Title, t.Due!.Value, t.Due.Value.AddDays(1), true), false);
        b.BorderThickness = new(1);
        b.Background = new SolidColorBrush(Colors.Transparent);
        ((StackPanel)b.Content).Children.Insert(0, new FontIcon { Glyph = "", FontSize = 10, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 2, 0, 0) });
        ((StackPanel)b.Content).Orientation = Orientation.Horizontal;
        ((StackPanel)b.Content).Spacing = 6;
        AutomationProperties.SetName(b, $"To do: {t.Title}, due {t.Due:ddd d MMM}");
        ToolTipService.SetToolTip(b, t.Detail != "" ? $"{t.Title}\n{t.Detail}" : t.Title);
        return b;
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
