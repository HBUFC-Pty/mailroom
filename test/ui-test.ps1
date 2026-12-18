<#
Clicks through Mailroom's demo mailbox the way a person does, with real mouse clicks and key presses, and checks what the
window shows after each step: which message is open, whether it stays open, read and flag state, where mail went, and
that the folder pane and the rows below hold still while a message is marked read (or several, clicked quickly), and that writing, sending (after its wait, and Undo in it), answering
and forwarding mail works (in the demo, Send only files the message in Sent Items), as do saving a message in Drafts, finishing and sending a draft, hiding a folder, trusting
a sender, leaving a mailing list with Unsubscribe, putting unread mail first, attachments (saved through the Windows save box, attached through the open box, forwarded), the
calendar (the month's day cards, and flagged mail in To do opening in Mail), and closing the
window to the notification area, where starting Mailroom again brings the same window back. It runs three
times: with changes
going through; with every change failing (--demo-offline), where what was shown must come back and a failed send keeps
what was typed; and with sample mail arriving while minimised (--demo-arrivals), for the taskbar badge. With
MAILROOM_IMAP_TEST set to a throwaway IMAP server on this PC (README: Test server), it runs a fourth time (--demo-imap):
signing in to that server through Add account, Other mail, and opening its mail.

    .\test\ui-test.ps1                       builds the Debug app first
    .\test\ui-test.ps1 -NoBuild              tests the last build
    .\test\ui-test.ps1 -FramesTo <folder>    also saves the filmed frames, to look at a jump
    .\test\ui-test.ps1 -ShotsTo <folder>     saves a picture of the screen at each failure (GitHub keeps them with the run)

It takes over the mouse and keyboard for about two minutes. It only ever clicks inside its own Mailroom demo windows, and it
stops without clicking if another window is in front. It never opens your real mailbox: it starts its own copy with --demo
on a fresh sample mailbox, and ends it with --demo --quit after each run. Exit code 0 means every check passed.
#>
param([switch]$NoBuild, [string]$FramesTo, [string]$ShotsTo)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$exe = Join-Path $root 'Mailroom\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\Mailroom.exe'
if (-not $NoBuild) {
    dotnet build (Join-Path $root 'Mailroom') -v q -nologo | Out-Null
    if ($LASTEXITCODE) { throw 'Build failed' }
}

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Input {
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int x, int y, uint data, IntPtr extra);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
  [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
  [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [StructLayout(LayoutKind.Sequential)] struct IconId { public int Size; public IntPtr Window; public uint Id; public Guid Item; }
  [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
  [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref IconId id, out RECT r);
  // The window's icon (Mailroom's is number 1) is in the notification area, shown or under its arrow.
  public static bool InTray(IntPtr h) { var id = new IconId { Window = h, Id = 1 }; id.Size = Marshal.SizeOf(id); RECT r; return Shell_NotifyIconGetRect(ref id, out r) == 0; }
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr m);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMenuString(IntPtr m, uint item, System.Text.StringBuilder s, int max, uint flags);
  // An open Win32 menu's items, as "First|Second|", read through its window (MN_GETHMENU).
  public static string MenuItems(IntPtr menuWindow) {
    var menu = SendMessage(menuWindow, 0x01E1, IntPtr.Zero, IntPtr.Zero); var all = new System.Text.StringBuilder();
    for (uint i = 0; i < GetMenuItemCount(menu); i++) { var s = new System.Text.StringBuilder(64); GetMenuString(menu, i, s, 64, 0x400); all.Append(s).Append('|'); }
    return all.ToString();
  }
  [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
  [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
  [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
  // Windows only lets the window in front hand over the front, so borrow its input queue for the moment of the switch.
  public static void Bring(IntPtr h) {
    uint me = GetCurrentThreadId(), front = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
    AttachThreadInput(me, front, true); BringWindowToTop(h); SetForegroundWindow(h); AttachThreadInput(me, front, false);
  }
}
"@
[Input]::SetProcessDPIAware() | Out-Null
# Watches parts of the test window frame by frame (PrintWindow: its own pixels only, never what is on screen) and counts,
# for each part, how often it changed from one frame to the next. A row that jumps or a list that redraws changes often.
Add-Type -ReferencedAssemblies System.Drawing @"
using System; using System.Collections.Generic; using System.Drawing; using System.Drawing.Imaging; using System.Diagnostics; using System.Runtime.InteropServices;
public static class Frames {
  [StructLayout(LayoutKind.Sequential)] public struct R { public int L, T, Ri, B; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out R r);
  [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  static byte[] Bytes(Bitmap bmp, Rectangle area) {
    var d = bmp.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    var bytes = new byte[area.Width * area.Height * 4];
    for (int y = 0; y < area.Height; y++) Marshal.Copy(d.Scan0 + y * d.Stride, bytes, y * area.Width * 4, area.Width * 4);
    bmp.UnlockBits(d);
    return bytes;
  }
  static bool Differs(byte[] a, byte[] b) {
    int diff = 0;
    for (int i = 0; i < a.Length; i += 4) if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) > 40) diff++;
    return diff > a.Length / 4 / 500; // more than 0.2% of the pixels
  }
  // Areas are in window pixels; saveDir (optional) keeps every frame of every area as a PNG.
  public static int[] Changes(IntPtr h, Rectangle[] areas, int ms, string saveDir) { return Changes(h, areas, ms, saveDir, 0); }
  // mergeMs: a change less than mergeMs after the area's last one is part of the same change, not a new one.
  public static int[] Changes(IntPtr h, Rectangle[] areas, int ms, string saveDir, int mergeMs) {
    if (string.IsNullOrEmpty(saveDir)) saveDir = null; else System.IO.Directory.CreateDirectory(saveDir);
    var counts = new int[areas.Length]; var prev = new byte[areas.Length][]; var last = new long[areas.Length]; var sw = Stopwatch.StartNew();
    for (int n = 0; sw.ElapsedMilliseconds < ms; n++) {
      R r; GetWindowRect(h, out r);
      using (var bmp = new Bitmap(r.Ri - r.L, r.B - r.T, PixelFormat.Format32bppArgb)) {
        using (var g = Graphics.FromImage(bmp)) { var dc = g.GetHdc(); PrintWindow(h, dc, 2); g.ReleaseHdc(dc); }
        for (int k = 0; k < areas.Length; k++) {
          if (saveDir != null) using (var part = bmp.Clone(areas[k], bmp.PixelFormat)) part.Save(saveDir + "\\" + n.ToString("00") + "-" + k + ".png");
          var b = Bytes(bmp, areas[k]);
          if (prev[k] != null && Differs(prev[k], b)) {
            var t = sw.ElapsedMilliseconds;
            if (counts[k] == 0 || t - last[k] >= mergeMs) counts[k]++;
            last[k] = t;
          }
          prev[k] = b;
        }
      }
    }
    return counts;
  }
}
"@
$A = [System.Windows.Automation.AutomationElement]
$Scope = [System.Windows.Automation.TreeScope]
$data = Join-Path $env:LOCALAPPDATA 'Mailroom'

function Named($name) { $win.FindFirst($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $name))) }
function Rows { (Named 'Messages').FindAll($Scope::Children, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) }
# Row names are what a screen reader hears: "Sender, Subject, read|unread[, flagged]"; folders: "Inbox, 2 unread".
function Row($subject) { foreach ($r in Rows) { if ($r.Current.Name -like "*$subject*") { return $r } }; $null }
function Open {
    $sel = (Named 'Messages').GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
    if ($sel.Count) { $sel[0].Current.Name } else { '' }
}
function Unread($rowName) { $rowName -match ', unread(,|$)' }
function Folder($name) {
    foreach ($f in (Named 'Folders').FindAll($Scope::Children, [System.Windows.Automation.Condition]::TrueCondition)) {
        if ($f.Current.Name -eq $name -or $f.Current.Name -like "$name, *") { return $f }
    }
    $null
}
# The [hidden] row ("[hidden], 1 folder, closed"); its brackets would be a wildcard to -like.
function HiddenRow {
    foreach ($f in (Named 'Folders').FindAll($Scope::Children, [System.Windows.Automation.Condition]::TrueCondition)) { if ($f.Current.Name.StartsWith('[hidden]')) { return $f } }
    $null
}
function OpenFolder { (Named 'Folders').GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection() | ForEach-Object { $_.Current.Name } }
function Count($folder) { if ((Folder $folder).Current.Name -match ', (\d+) unread$') { [int]$Matches[1] } else { 0 } }
# An open menu sits in the window's tree or in a popup window of the same process.
# A menu slides open: on a slow runner its items are found while still moving, and a click where one was lands beside it
# (seen 17 Dec: Move, then Archive, missed). So this waits, up to 5 s, for the item to be there and hold still.
function MenuItem($name) {
    $c = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem)),
        (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $name)))
    function Find {
        $item = $win.FindFirst($Scope::Descendants, $c)
        if ($item) { return $item }
        foreach ($w in $A::RootElement.FindAll($Scope::Children, (New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $proc.Id)))) {
            $item = $w.FindFirst($Scope::Descendants, $c); if ($item) { return $item }
        }
        $null
    }
    $last = $null
    for ($i = 0; $i -lt 33; $i++) {
        $item = Find
        if ($item) { $r = $item.Current.BoundingRectangle; if (-not $r.IsEmpty -and $r -eq $last) { return $item }; $last = $r }
        Start-Sleep -Milliseconds 150
    }
    $item
}

# Input only reaches the test window: it must be in front, and the point clicked must belong to it.
function Front {
    for ($i = 0; $i -lt 6; $i++) {
        if ([Input]::GetForegroundWindow() -eq $hwnd) { return }
        [Input]::Bring($hwnd); Start-Sleep -Milliseconds 300
    }
    throw 'Could not bring the Mailroom test window to the front, so nothing was clicked.'
}
# -Watch: instead of waiting, films the rows below the one clicked and the folder pane for 1.5 s; $moved then holds how
# many times each changed from one frame to the next. -Right: a right-click. -Quick: the next click comes 150 ms later.
# -Double: a double-click.
function Click($el, $what, [switch]$Watch, [switch]$Right, [switch]$Quick, [switch]$Double) {
    if ($null -eq $el) { throw "Not on screen: $what" }
    $r = $el.Current.BoundingRectangle
    if ($r.IsEmpty) { throw "Not visible, so not clicked: $what" }
    $p = New-Object Input+POINT
    $p.X = [int]($r.X + [Math]::Min($r.Width / 2, 120)); $p.Y = [int]($r.Y + $r.Height / 2)
    Front
    if ([Input]::GetAncestor([Input]::WindowFromPoint($p), 3) -ne $hwnd) { throw "Another window covers '$what' in the test window, so it was not clicked." }
    # After a click in the folder pane the next click is often on a row of the list it loads, so that pause stays 0.9 s.
    # Elsewhere 0.5 s: what comes next waits for its own result (Check, Steady, Compose, Shut, MenuItem, Dialog).
    $folders = if ($hwnd -eq $mainHwnd) { Named 'Folders' }
    $pause = if ($Quick) { 150 } elseif ($folders -and $folders.Current.BoundingRectangle.Contains($r)) { 900 } else { 500 }
    if ($Watch) {
        $wr = New-Object Frames+R; [Frames]::GetWindowRect($hwnd, [ref]$wr) | Out-Null
        function Area($b, $top) { New-Object System.Drawing.Rectangle ([int]($b.X - $wr.L)), ([int]($top - $wr.T)), ([int]$b.Width), ([int]($b.Bottom - $top - 4)) }
        $areas = [System.Drawing.Rectangle[]]@((Area (Named 'Messages').Current.BoundingRectangle ($r.Bottom + 3)), (Area (Named 'Folders').Current.BoundingRectangle (Named 'Folders').Current.BoundingRectangle.Top))
    }
    [Input]::SetCursorPos($p.X, $p.Y) | Out-Null
    $down, $up = if ($Right) { 8, 16 } else { 2, 4 }
    [Input]::mouse_event($down, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 70; [Input]::mouse_event($up, 0, 0, 0, [IntPtr]::Zero)
    if ($Double) { Start-Sleep -Milliseconds 50; [Input]::mouse_event($down, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 70; [Input]::mouse_event($up, 0, 0, 0, [IntPtr]::Zero) }
    if ($Watch) { $script:moved = [Frames]::Changes($hwnd, $areas, 1500, $FramesTo) } else { Start-Sleep -Milliseconds $pause }
}
function Key($vk) {
    Front
    [Input]::keybd_event($vk, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 40; [Input]::keybd_event($vk, 0, 2, [IntPtr]::Zero)
    Start-Sleep -Milliseconds 500
}
Add-Type -AssemblyName System.Windows.Forms
function Typed($text) { Front; [System.Windows.Forms.SendKeys]::SendWait($text); Start-Sleep -Milliseconds 400 }
# A text box by its name (a label with the same words is not one).
function Field($name) {
    $win.FindFirst($Scope::Descendants, (New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)),
        (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $name)))))
}
function Value($name) { (Field $name).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value }
# The suggestions open under an address box (UI Automation shows each twice; the copies on screen count), and their names,
# as a screen reader says them ("Ana Smith, ana@club.example"), each once. Waits up to 3 seconds for the first to show.
function SuggestionItems {
    @($win.FindAll($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem))) | Where-Object { -not $_.Current.BoundingRectangle.IsEmpty })
}
function Suggestions {
    for ($i = 0; $i -lt 10 -and (SuggestionItems).Count -eq 0; $i++) { Start-Sleep -Milliseconds 300 }
    @(SuggestionItems | ForEach-Object { $_.Current.Name } | Select-Object -Unique)
}
function Texts { @($win.FindAll($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))) | ForEach-Object { $_.Current.Name }) }
# Some text in the window starts with these words, within 3 seconds (or $tries times 0.3 seconds).
function Says($start, $tries = 10) {
    for ($i = 0; $i -lt $tries; $i++) {
        if (Texts | Where-Object { $_ -like "$start*" }) { return $true }
        Start-Sleep -Milliseconds 300
    }
    $false
}
# A compose window is a window of its own, found by its title; while one is in use, clicks and reads go to it. Main goes back.
function Window($title) {
    $A::RootElement.FindFirst($Scope::Children, (New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $proc.Id)),
        (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $title)))))
}
function Compose($title) {
    for ($i = 0; $i -lt 20; $i++) {
        $w = Window $title
        if ($w) { $script:win = $w; $script:hwnd = [IntPtr]$w.Current.NativeWindowHandle; Start-Sleep -Seconds 2; return $true }
        Start-Sleep -Milliseconds 250
    }
    $false
}
# A button whose name starts with these words: a file's button says "Name, size".
function Buttons { @($win.FindAll($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))) | ForEach-Object { $_.Current.Name }) }
function Button($start) {
    foreach ($b in $win.FindAll($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)))) { if ($b.Current.Name.StartsWith($start)) { return $b } }
    $null
}
# The Windows file box Mailroom opened (Save As, Open): types a full path into it and presses Enter. It belongs to the
# window that opened it, and UI Automation shows it inside that window. $again, if given, is the click that opens it, made
# once more when no box came in 5 seconds: GitHub's machines have lost that click (no box, and the window took Send next).
# Up to 15 s: a Windows file box is the slowest thing here to open (17 Dec, GitHub: Save As came after the 5 s this was).
function Dialog($title, $path, $again) {
    for ($i = 0; $i -lt 60; $i++) {
        if ($i -eq 20 -and $again) { & $again }
        $d = $win.FindFirst($Scope::Children, (New-Object System.Windows.Automation.PropertyCondition($A::NameProperty, $title)))
        if ($d) {
            $keep = $hwnd; $script:hwnd = [IntPtr]$d.Current.NativeWindowHandle
            Start-Sleep -Milliseconds 800
            Typed ($path -replace '([+^%~(){}\[\]])', '{$1}'); Typed '{ENTER}'
            $script:hwnd = $keep; Start-Sleep -Milliseconds 1200
            return $true
        }
        Start-Sleep -Milliseconds 250
    }
    $false
}
# The compose window in use has closed, within 3 seconds (or $tries times 0.3: a sent mail first waits 8 in the demo).
function Shut($tries = 10) { for ($i = 0; $i -lt $tries; $i++) { if (-not [Input]::IsWindow($hwnd)) { return $true }; Start-Sleep -Milliseconds 300 }; $false }
function Main { $script:win = $main; $script:hwnd = $mainHwnd }
# The open message must be this one, given up to 5 seconds to open, then stay put: sampled 8 times over 1.6 seconds.
# -Now: it is open already and must not change at all (no waiting: a message that left and came back would pass).
function Steady($subject, [switch]$Now) {
    $until = [DateTime]::Now.AddSeconds($(if ($Now) { 0 } else { 5 }))
    while ((Open) -notlike "*$subject*") { if ([DateTime]::Now -ge $until) { return $false }; Start-Sleep -Milliseconds 200 }
    for ($i = 0; $i -lt 8; $i++) { if ((Open) -notlike "*$subject*") { return $false }; Start-Sleep -Milliseconds 200 }
    $true
}

$failed = 0
# -ShotsTo: the whole screen as it was when a check failed, named by the failure's number and the check.
function Shot($what) {
    if (-not $ShotsTo) { return }
    New-Item -ItemType Directory -Force $ShotsTo | Out-Null
    $s = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap $s.Width, $s.Height
    $g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($s.Location, [System.Drawing.Point]::Empty, $s.Size); $g.Dispose()
    $bmp.Save((Join-Path $ShotsTo ('{0:00} {1}.png' -f $script:failed, ($what -replace '[^\w ,-]', ''))), [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
}
# $ok as a { block } is asked again every 300 ms for up to 5 seconds: for what a click or key brings about, which GitHub's
# machines (drawing without a graphics card) can take seconds to show. A { block } for $seen is read once that is over.
# What must not happen, or must stay as it is, is a plain value, read once: waiting could let a wrong moment pass.
function Check($what, $ok, $seen = '') {
    if ($ok -is [scriptblock]) {
        $__ask = $ok; $__until = [DateTime]::Now.AddSeconds(5)
        do { $ok = try { [bool](& $__ask) } catch { $false }; if (-not $ok) { Start-Sleep -Milliseconds 300 } } until ($ok -or [DateTime]::Now -gt $__until)
    }
    else { $ok = [bool]$ok }
    if ($seen -is [scriptblock]) { $seen = try { & $seen } catch { $_.Exception.Message } }
    if (-not $ok) { $script:failed++; Shot $what }
    Write-Host ('{0}  {1}{2}' -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $what, $(if ($ok) { '' } else { "   (saw: $seen)" }))
}

$agenda = 'Agenda for Monday'; $booking = 'Your booking is confirmed'; $quote = 'Quote for 40 training tops'
$pitch = 'Pitch 2 closed on Saturday'; $news = 'This month in local football'; $invoice = 'Invoice 2026-118 paid'

$tests = [ordered]@{
    # Changes go through, as with a signed-in account.
    '--demo' = {
        Check 'opens the newest message at start' { (Open) -like "*$agenda*" } { Open }
        Check 'does not mark it read by itself' (Unread (Open)) (Open)
        Check 'two unread to start' { (Count 'All inboxes') -eq 2 } { Count 'All inboxes' }

        Click (Row $booking) 'an unread message' -Watch
        Check 'message rows below the clicked one hold still' ($moved[0] -eq 0) "$($moved[0]) changes"
        Check 'folder pane updates its counts without redrawing' ($moved[1] -le 1) "$($moved[1]) changes"
        Check 'clicked message opens and stays open' (Steady $booking) (Open)
        Check 'clicked message is marked read' { -not (Unread (Open)) } { Open }
        Key 0x28  # Down arrow, straight after the click: the keyboard must still be on the list
        Check 'Down arrow works straight after marking read' (Steady $quote) (Open)
        Key 0x26
        Check 'the other unread message stays unread' (Unread (Row $agenda).Current.Name) (Row $agenda).Current.Name
        Check 'unread count drops to 1' { (Count 'All inboxes') -eq 1 } { Count 'All inboxes' }

        Click (Row $quote) 'a read message'
        Check 'a read message opens and stays open' (Steady $quote) (Open)
        Key 0x26  # Up arrow
        Check 'Up arrow opens the message above' (Steady $booking) (Open)
        Key 0x28  # Down arrow
        Check 'Down arrow opens the message below' (Steady $quote) (Open)

        Click (Named 'Flag') 'Flag'
        Check 'Flag flags it' { (Open) -match ', flagged$' } { Open }
        Check 'button now says Unflag' { $null -ne (Named 'Unflag') } ''
        Check 'still open after Flag' (Steady $quote -Now) (Open)

        Click (Named 'Mark read or unread') 'Mark read or unread'
        Check 'Mark unread makes it unread' { Unread (Open) } { Open }

        # The list's order: Unread puts unread mail on top (each part newest first), Newest first puts it back.
        function Order { @(Rows | ForEach-Object { $_.Current.Name }) }
        Click (Named 'Unread first') 'Unread'
        Check 'Unread puts unread mail on top' { $o = @(Order); $o[0] -like "*$agenda*" -and $o[1] -like "*$quote*" -and $o[2] -like "*$booking*" } { (Order) -join ' | ' }
        Click (Named 'Newest first') 'Newest first'
        Check 'Newest first puts it back' { $o = @(Order); $o[1] -like "*$booking*" -and $o[2] -like "*$quote*" } { (Order) -join ' | ' }
        Check 'the open message stays open as the order changes' (Steady $quote -Now) (Open)

        Click (Row $quote) 'the open message'
        Check 'clicking the open unread message marks it read' { -not (Unread (Open)) } { Open }

        Click (Named 'Delete') 'Delete'
        Check 'Delete takes it out of the list' { $null -eq (Row $quote) } ''
        Check 'the next message opens' (Steady $pitch) (Open)
        Click (Named 'Archive') 'Archive'
        Check 'Archive takes it out of the list' { $null -eq (Row $pitch) } ''
        Check 'the next message opens after Archive' (Steady $news) (Open)

        Click (Named 'Move') 'Move'
        Click (MenuItem 'Archive') 'Move menu: Archive'
        Check 'Move to Archive takes it out of the list' { $null -eq (Row $news) } ''
        Check 'the next message opens after Move' (Steady $invoice) (Open)

        Click (Folder 'Archive') 'Archive folder'
        Check 'Archive folder holds the archived and moved mail' { $null -ne (Row $pitch) -and $null -ne (Row $news) } { (Order) -join ' | ' }
        function ListTitle { $win.FindFirst($Scope::Descendants, (New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, 'ListTitle'))).Current.Name }
        Check 'the list is titled with the folder name alone' { (ListTitle) -eq 'Archive' } { ListTitle }
        # The status bar is left out of a FindFirst search (UI Automation and WinUI), but walking the tree reaches it.
        function Walked($name, $e = $win) { $tw = [System.Windows.Automation.TreeWalker]::RawViewWalker; for ($c = $tw.GetFirstChild($e); $c; $c = $tw.GetNextSibling($c)) { if ($c.Current.Name -eq $name) { return $c }; $f = Walked $name $c; if ($f) { return $f } }; $null }
        Click (Walked 'Sync now') 'Sync now'
        Check 'Sync now keeps the folder and its mail' { (OpenFolder) -like 'Archive*' -and $null -ne (Row $news) } { "open: $(OpenFolder)" }

        # Unsubscribing: the newsletter's list is left by email, which the demo files in Sent Items (checked there below).
        Click (Row $pitch) $pitch
        Start-Sleep -Milliseconds 400  # read once, so the pane must have switched from the mail open before
        Check 'mail from no list offers no Unsubscribe' ($null -eq (Named 'Unsubscribe from this list')) ''
        Click (Row $news) $news
        Check 'mail from a list offers Unsubscribe' { $null -ne (Named 'Unsubscribe from this list') } ''
        Click (Named 'Unsubscribe from this list') 'Unsubscribe'
        Check 'Unsubscribe says what it will do first' (Says 'Mailroom sends an email to unsubscribe@example.com') ((Texts | Where-Object { $_ -like 'Mailroom*' }) -join ' | ')
        Click (Named 'Unsubscribe') 'the box: Unsubscribe'
        Check 'then the button says it is done' { $null -ne (Named 'Unsubscribed from this list') } { (Buttons | Where-Object { $_ -like 'Unsub*' }) -join ' | ' }

        # Writing mail: a new message typed and sent, then an answer and a forward opened and closed.
        Click (Named 'New mail') 'New mail'
        Check 'New mail opens a compose window' (Compose 'New message') ''
        Click (Field 'To') 'To'; Typed 'ana@example.com'
        Click (Field 'Subject') 'Subject'; Typed 'Kit order'
        Check 'the compose window takes the subject as its title' { $win.Current.Name -eq 'Kit order' } { $win.Current.Name }
        Click (Named 'Message body') 'the message body'; Typed 'Forty tops, please.'
        Typed '^a'
        Click (Named 'Bold') 'Bold'
        Click (Named 'Send') 'Send'
        Check 'Send waits first, counting down, with Undo, and the message locked' { (Texts) -like 'Sending in*' -and $null -ne (Named 'Undo') -and -not (Field 'To').Current.IsEnabled } { (Texts) -join ' | ' }
        Click (Named 'Undo') 'Undo'
        Check 'Undo keeps the window, as typed, to change' { [Input]::IsWindow($hwnd) -and (Texts) -like 'Not sent.*' -and (Field 'To').Current.IsEnabled -and (Value 'Subject') -eq 'Kit order' -and $null -eq (Named 'Undo') } { (Texts) -join ' | ' }
        Click (Named 'Send') 'Send, again'
        Check 'Send closes the compose window once its wait is over' (Shut 40) ''
        Main
        Click (Folder 'Sent Items') 'Sent Items'
        # Once: had Undo not stopped the first Send, that copy would have gone before this one, so it would be here by now.
        Check 'the sent mail is in Sent Items, to whom it went, once (Undo sent nothing)' { (Row 'Kit order').Current.Name -like 'To: ana@example.com, Kit order*' -and @(Order | Where-Object { $_ -like '*Kit order*' }).Count -eq 1 } { (Order) -join ' | ' }
        Check 'so is the email that left the newsletter list' { $null -ne (Row 'To: unsubscribe@example.com, Unsubscribe') } { (Order) -join ' | ' }

        Click (Folder 'Archive') 'Archive folder'
        Click (Row $pitch) 'a message to answer'
        Click (Named 'Reply all') 'Reply all'
        Check 'Reply all opens with RE: and the subject' (Compose "RE: $pitch") ''
        Check 'Reply all goes to the sender and leaves me out' { (Value 'To') -eq 'Groundskeeper <sender@example.com>' -and (Value 'Cc') -eq '' } { "To: $(Value 'To'), Cc: $(Value 'Cc')" }
        Click (Named 'Discard message') 'Discard'
        Check 'an untouched reply closes without asking' (Shut) ''
        Main
        Click (Named 'Forward') 'Forward'
        Check 'Forward opens with FW: and an empty To' ((Compose "FW: $pitch") -and (Value 'To') -eq '') ''
        Click (Named 'Discard message') 'Discard'
        Check 'an untouched forward closes without asking' (Shut) ''
        Main
        # Draft reply: the demo writes a set reply, no Sonar or Claude; it opens to check, nothing is sent.
        Click (Named 'Draft reply') 'Draft reply'
        Check 'Draft reply opens a reply with RE: and the sender' ((Compose "RE: $pitch") -and (Value 'To') -eq 'Groundskeeper <sender@example.com>') { "To: $(Value 'To')" }
        Click (Named 'Discard message') 'Discard'
        if (-not (Shut)) { Click (Named 'Discard') 'Discard, in the question' }
        Check 'the drafted reply closes on Discard, unsent' (Shut) ''
        Main

        # A draft: double-click or Edit opens it as it was saved; sent, it leaves Drafts and is in Sent Items.
        $draft = 'Minibus for the away game'
        Check 'mail that is not a draft offers no Edit' ($null -eq (Named 'Edit this draft')) ''
        Click (Folder 'Drafts') 'Drafts'
        Click (Row $draft) 'the draft' -Double
        Check 'double-clicking a draft opens it in a compose window' (Compose $draft) ''
        Click (Named 'Discard message') 'Discard'
        Check 'an untouched draft closes without asking' (Shut) ''
        Main
        Click (Named 'Edit this draft') 'Edit'
        Check 'Edit opens the draft too' (Compose $draft) ''
        Check 'as it was saved, to whom it was going' { (Value 'To') -eq 'Gus Field <gus@club.example>' -and (Value 'Subject') -eq $draft } { "To: $(Value 'To'), Subject: $(Value 'Subject')" }
        Click (Named 'Send') 'Send the draft'
        Check 'Send closes the draft once its wait is over' (Shut 60) ''  # the wait, then sending, then moving the draft: 11 s here
        Main
        Check 'the sent draft leaves Drafts' { $null -eq (Row $draft) } { (Order) -join ' | ' }
        Click (Folder 'Sent Items') 'Sent Items'
        Check 'and is in Sent Items, to whom it went' { (Row $draft).Current.Name -like "To: Gus Field, $draft*" } { (Order) -join ' | ' }

        # Saving: closing a message with something in it offers to keep it in Drafts; it opens again as saved, and saved again
        # it takes the old one's place.
        function CloseWindow { $win.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() }
        Click (Named 'New mail') 'New mail'
        Compose 'New message' | Out-Null
        Click (Field 'To') 'To'; Typed 'cara@club.example'
        Click (Named 'Message body') 'the message body'; Typed 'Can we have pitch 3?'
        Click (Field 'Subject') 'Subject'; Typed 'Pitch booking'
        CloseWindow
        Check 'closing a message with changes offers to save it' { [Input]::IsWindow($hwnd) -and $null -ne (Named 'Save') -and $null -ne (Named 'Keep writing') } { (Texts) -join ' | ' }
        Click (Named 'Save') 'Save, in the question'
        Check 'Save closes the window' (Shut 20) ''
        Main
        Click (Folder 'Drafts') 'Drafts'
        Check 'the saved message is in Drafts, to whom it goes' { (Row 'Pitch booking').Current.Name -like 'To: cara@club.example, Pitch booking*' } { (Order) -join ' | ' }
        Click (Row 'Pitch booking') 'the saved draft' -Double
        Check 'it opens as it was saved' { (Compose 'Pitch booking') -and (Value 'To') -eq 'cara@club.example' } { "To: $(Value 'To')" }
        Click (Field 'Subject') 'Subject'; Typed '{END} on Sunday'
        CloseWindow
        Click (Named 'Save') 'Save, in the question'
        Check 'saved again, it closes' (Shut 20) ''
        Main
        Check 'and takes the old one''s place in Drafts' { $null -ne (Row 'Pitch booking on Sunday') -and @(Order | Where-Object { $_ -like '*Pitch booking*' }).Count -eq 1 } { (Order) -join ' | ' }
        Click (Folder 'Archive') 'Archive folder'

        # Hiding a folder: it goes into a closed [hidden] group, which opens and closes when picked; Show folder puts it back.
        Click (Folder 'Drafts') 'Drafts' -Right
        Click (MenuItem 'Hide folder') 'folder menu: Hide folder'
        Check 'Hide folder takes it out of the pane, into a closed [hidden]' { $null -eq (Folder 'Drafts') -and (HiddenRow).Current.Name -eq '[hidden], 1 folder, closed' } { (HiddenRow).Current.Name }
        Click (HiddenRow) '[hidden]'
        Check 'picking [hidden] opens it and keeps the open folder' { $null -ne (Folder 'Drafts') -and (HiddenRow).Current.Name -like '*, open' -and (OpenFolder) -like 'Archive*' } { "$((HiddenRow).Current.Name); open: $(OpenFolder)" }
        Click (Folder 'Drafts') 'the hidden Drafts folder'
        Click (HiddenRow) '[hidden]'
        Check 'closing [hidden] around the open folder goes to All inboxes' { $null -eq (Folder 'Drafts') -and (OpenFolder) -like 'All inboxes*' } { "open: $(OpenFolder)" }
        Click (HiddenRow) '[hidden]'
        Click (Folder 'Drafts') 'Drafts' -Right
        Click (MenuItem 'Show folder') 'folder menu: Show folder'
        Check 'Show folder puts it back, and [hidden] goes' { $null -ne (Folder 'Drafts') -and $null -eq (HiddenRow) } ''

        # Collapsing an account: double-click its name and its folders go, along with the open one; right-click, Expand brings them back.
        # The name's row stays the same row throughout: a replaced row fades out and back in, so the name looked to jump.
        Click (Folder 'Archive') 'Archive'
        $accountRow = (Folder 'demo@example.com').GetRuntimeId() -join '.'
        Click (Folder 'demo@example.com') 'the account name' -Double
        Check 'double-clicking the account collapses it and goes to All inboxes' { $null -eq (Folder 'Inbox') -and (Folder 'demo@example.com').Current.Name -like '*, collapsed' -and (OpenFolder) -like 'All inboxes*' } { "$((Folder 'demo@example.com').Current.Name); open: $(OpenFolder)" }
        Click (Folder 'demo@example.com') 'the account name' -Right
        Click (MenuItem 'Expand') 'account menu: Expand'
        Check 'right-click, Expand brings its folders back' { $null -ne (Folder 'Inbox') -and (Folder 'demo@example.com').Current.Name -notlike '*collapsed*' } { (Folder 'demo@example.com').Current.Name }
        Check 'the account name stays put as it collapses and expands' ($accountRow -eq ((Folder 'demo@example.com').GetRuntimeId() -join '.')) 'its row was replaced'

        # Trusted senders: Always show from this sender loads the pictures now and whenever their mail opens; Stop trusting undoes it.
        Click (Folder 'All inboxes') 'All inboxes'
        Click (Row $agenda) 'a message with a remote picture'
        Check 'pictures blocked at first' { (Says 'Pictures in this message are blocked') -and $null -ne (Named 'Show pictures') } { (Texts) -join ' | ' }
        Click (Named 'Always show from this sender') 'Always show from this sender'
        Check 'trusting the sender shows their pictures' { (Says 'Pictures are shown because you trust sender@example.com') -and $null -eq (Named 'Show pictures') } { (Texts) -join ' | ' }
        Click (Row $booking) 'another message'
        Click (Row $agenda) 'the message with the picture again'
        Check 'opened again, its pictures load at once' { (Says 'Pictures are shown because you trust') -and $null -eq (Named 'Show pictures') } { (Texts) -join ' | ' }
        Click (Named 'Stop trusting') 'Stop trusting'
        Check 'Stop trusting blocks them again' { (Says 'Pictures in this message are blocked') -and $null -ne (Named 'Show pictures') } { (Texts) -join ' | ' }

        # Attachments: a received file saved with Save as; a forward takes the file along; a picked file goes with new mail.
        Click (Row $invoice) 'a message with a file'
        Check 'its file shows, with its size' { $null -ne (Button 'Receipt 2026-118.pdf, ') } { (Buttons) -join ' | ' }
        Click (Button 'Receipt 2026-118.pdf') 'the file' -Right
        Click (MenuItem 'Save as') 'file menu: Save as'
        $saved = Join-Path $scratch 'Receipt saved.pdf'
        Check 'Save as opens the Windows save box' (Dialog 'Save As' $saved) ''
        function Saved { if (Test-Path $saved) { , [IO.File]::ReadAllBytes($saved) } else { , [byte[]]@() } }
        Check 'the file is saved whole' { $b = Saved; $b.Length -gt 100 -and [Text.Encoding]::ASCII.GetString($b, 0, 5) -eq '%PDF-' -and [Text.Encoding]::ASCII.GetString($b).TrimEnd() -like '*%%EOF' } { "$((Saved).Length) bytes" }
        Check 'and marked as from the internet' { (Get-Content $saved -Stream Zone.Identifier -ErrorAction SilentlyContinue) -contains 'ZoneId=3' } ''
        Click (Named 'Forward') 'Forward'
        Check 'Forward takes the file along' ((Compose "FW: $invoice") -and $null -ne (Named 'Remove Receipt 2026-118.pdf')) ((Buttons) -join ' | ')
        Click (Named 'Discard message') 'Discard'
        Check 'an untouched forward with a file closes without asking' (Shut) ''
        Main
        # The file's contents come after the window opens (here, as from Gmail, a moment later); saved, it goes along.
        Click (Named 'Forward') 'Forward, again'
        Compose "FW: $invoice" | Out-Null
        Click (Field 'To') 'To'; Typed 'dan@club.example'
        CloseWindow
        Click (Named 'Save') 'Save, in the question'
        Check 'a forward with a file saves' (Shut 20) ''
        Main
        Click (Folder 'Drafts') 'Drafts'
        Click (Row "FW: $invoice") 'the saved forward'
        Check 'the saved forward keeps its file' { $null -ne (Button 'Receipt 2026-118.pdf, ') } { (Buttons) -join ' | ' }
        Click (Folder 'All inboxes') 'All inboxes'
        Click (Named 'New mail') 'New mail'
        Compose 'New message' | Out-Null
        # Address suggestions, from the demo's sent mail: To lists the 5 people mail goes to most, a letter narrows them to
        # names and addresses starting with it, and a click puts that person in To. The window putting the caret in To opens no list.
        Check 'no list until To is clicked' ((Suggestions).Count -eq 0) ((Suggestions) -join ' | ')
        Click (Field 'To') 'To'
        $list = @(Suggestions) # @(): one name comes back as a string, and [0] of a string is its first letter
        Check 'To suggests the 5 people mail goes to most, most first' ($list.Count -eq 5 -and $list[0] -like 'Ana Smith, *' -and $list[1] -like 'Ben Jones, *') ($list -join ' | ')
        Typed 'b'
        $list = @(Suggestions)
        Check 'a typed letter narrows them' ($list.Count -eq 1 -and $list[0] -eq 'Ben Jones, ben@club.example') ($list -join ' | ')
        Click (SuggestionItems | Where-Object { $_.Current.Name -like 'Ben Jones, *' } | Select-Object -First 1) 'the suggestion Ben Jones'
        Check 'a click on one puts that person in To, and the list closes' ((Value 'To') -eq 'Ben Jones <ben@club.example>; ' -and (Suggestions).Count -eq 0) "To: $(Value 'To'), list: $((Suggestions) -join ' | ')"
        Click (Field 'Subject') 'Subject'; Typed 'Kit sizes'
        Click (Named 'Attach file') 'Attach'
        Check 'Attach opens the Windows open box' (Dialog 'Open' $sizes { Click (Named 'Attach file') 'Attach, once more' }) ''
        Check 'the picked file is attached' { $null -ne (Named 'Remove sizes.csv') } { (Buttons) -join ' | ' }
        Click (Named 'Send') 'Send'
        Check 'Send with a file closes the window once its wait is over' (Shut 40) ''
        Main
        Click (Folder 'Sent Items') 'Sent Items'
        Click (Row 'Kit sizes') 'the sent mail with a file'
        Check 'the sent copy lists the file' { $null -ne (Button 'sizes.csv, 21 bytes') } { (Buttons) -join ' | ' }

        # The calendar, in place of the mail panes: the demo's events on their days, a task on the day it is due, and beside
        # them To do: tasks with no date and flagged mail, which opens in Mail when picked.
        function ToDo { @((Named 'To do list').FindAll($Scope::Children, [System.Windows.Automation.Condition]::TrueCondition)) }
        Click (Folder 'All inboxes') 'All inboxes'
        Click (Row $agenda) $agenda
        Click (Named 'Flag') 'Flag'
        Click (Named 'Calendar') 'Calendar'
        Check 'Calendar opens on this month, in place of the mail, with today''s events' { $null -eq (Named 'Messages') -and $null -ne (Button 'Training, 18:00 to 19:30, Pitch 1') -and $null -ne (Button 'Kit fitting, ') } { (Buttons) -join ' | ' }
        # Tomorrow's meeting and the task due in two days are in next month's cards on the last days of a month.
        if ((Get-Date).AddDays(1).Month -ne (Get-Date).Month) { Click (Named 'Next') 'Next' }
        Check 'the month shows tomorrow''s meeting' { $null -ne (Button 'Committee meeting, ') } { (Buttons) -join ' | ' }
        Click (Named 'Today') 'Today'
        if ((Get-Date).AddDays(2).Month -ne (Get-Date).Month) { Click (Named 'Next') 'Next' }
        Check 'the month shows the task on the day it is due' { $null -ne (Button 'To do: Send the kit order') } { (Buttons) -join ' | ' }
        Click (Named 'Today') 'Today'
        Click (Named 'Next') 'Next'
        Check 'Next: the month after, without today''s training' { $null -eq (Button 'Training, ') } { (Buttons) -join ' | ' }
        Click (Named 'Today') 'Today'
        function ToDoNames { @(ToDo | ForEach-Object { $_.Current.Name }) }
        Check 'To do lists the task with no date and the flagged mail' { $t = @(ToDoNames); $t -contains 'Book the minibus, to do, For the away game' -and $t -contains "$agenda, flagged mail from Weekly planning" } { (ToDoNames) -join ' | ' }
        Click (ToDo | Where-Object { $_.Current.Name -like "$agenda,*" }) 'the flagged mail in To do'
        Check 'picking flagged mail opens it in Mail' { $null -ne (Named 'Messages') -and (Steady $agenda) } { Open }
        Click (Named 'Flag') 'Unflag'

        # Switching mail, filmed in the reading pane: the header and the mail's text change together, once a switch. When
        # each mail loaded a page of its own, the text came about 150 ms after the header: two changes a switch. Together
        # can still mean two frames in a row (filmed here 13 Dec: 20 to 30 ms apart, up to 10 changes for 6 switches), so a
        # change within 100 ms of the last one counts as the same change.
        Click (Folder 'All inboxes') 'All inboxes'
        Click (Row $agenda) $agenda
        $wr = New-Object Frames+R; [Frames]::GetWindowRect($hwnd, [ref]$wr) | Out-Null
        $x = [int]((Named 'Messages').Current.BoundingRectangle.Right - $wr.L + 24); $y = [int](($wr.B - $wr.T) / 6)
        $pane = [System.Drawing.Rectangle[]]@(New-Object System.Drawing.Rectangle $x, $y, ([int]($wr.Ri - $wr.L - $x - 40)), ([int]($wr.B - $wr.T - $y - 60)))
        $film = [powershell]::Create().AddScript({ param($h, $a, $d) [Frames]::Changes($h, $a, 4500, $d, 100) }).AddArgument($hwnd).AddArgument($pane).AddArgument($FramesTo)
        $job = $film.BeginInvoke()
        $switches = $booking, $agenda, $invoice, $agenda, $booking, $agenda
        foreach ($s in $switches) { Click (Row $s) $s -Quick; Start-Sleep -Milliseconds 350 }
        $changes = $film.EndInvoke($job)[0]; $film.Dispose()
        Check 'switching mail redraws the reading pane once a switch' ($changes -ge 1 -and $changes -le $switches.Count * 1.5) "$changes changes for $($switches.Count) switches"

        # The notification area: closing the window (Alt+F4) leaves Mailroom running there, and starting it again brings the
        # same window back instead of a second Mailroom. Only Explorer gets real clicks on the icon (which may sit under the
        # ^ arrow), so the test sends the window what Explorer sends it for a click and a right-click.
        function Hidden { for ($i = 0; $i -lt 10 -and [Input]::IsWindowVisible($hwnd); $i++) { Start-Sleep -Milliseconds 300 }; -not [Input]::IsWindowVisible($hwnd) }
        function Shown { for ($i = 0; $i -lt 10 -and -not [Input]::IsWindowVisible($hwnd); $i++) { Start-Sleep -Milliseconds 300 }; [Input]::IsWindowVisible($hwnd) }
        Check 'tray: its icon is in the notification area' ([Input]::InTray($hwnd)) ''
        Typed '%{F4}'
        Check 'tray: closing the window hides it, and Mailroom keeps running' ((Hidden) -and -not $proc.HasExited) "visible: $([Input]::IsWindowVisible($hwnd)), running: $(-not $proc.HasExited)"
        [Input]::PostMessage($hwnd, 0x8001, [IntPtr]1, [IntPtr]0x202) | Out-Null  # a click on the icon (WM_LBUTTONUP)
        Check 'tray: clicking the icon shows the window' (Shown) ''
        Typed '%{F4}'; Hidden | Out-Null
        [Input]::PostMessage($hwnd, 0x8001, [IntPtr]1, [IntPtr]0x205) | Out-Null  # a right-click (WM_RBUTTONUP)
        # Up to 5 seconds for the menu: on GitHub's machines it once took longer than the 0.8 s this used to give it.
        for ($i = 0; $i -lt 25; $i++) {
            Start-Sleep -Milliseconds 200
            $menuWin = $A::RootElement.FindFirst($Scope::Children, (New-Object System.Windows.Automation.AndCondition(
                (New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $proc.Id)),
                (New-Object System.Windows.Automation.PropertyCondition($A::ClassNameProperty, '#32768')))))
            if ($menuWin) { break }
        }
        $items = if ($menuWin) { [Input]::MenuItems([IntPtr]$menuWin.Current.NativeWindowHandle) } else { 'no menu' }
        Check 'tray: right-clicking the icon offers Open Mailroom and Quit Mailroom' ($items -eq 'Open Mailroom|Quit Mailroom|') $items
        if ($menuWin) {
            $m = [IntPtr]$menuWin.Current.NativeWindowHandle
            [Input]::PostMessage($m, 0x100, [IntPtr]0x28, [IntPtr]0) | Out-Null; Start-Sleep -Milliseconds 300  # Down: Open Mailroom
            [Input]::PostMessage($m, 0x100, [IntPtr]0x0D, [IntPtr]0) | Out-Null  # Enter
        }
        Check 'tray: Open Mailroom shows the window' (Shown) ''
        Typed '%{F4}'; Hidden | Out-Null
        $again = Start-Process $exe '--demo' -PassThru -Wait
        Check 'tray: starting it again shows the same window, and the second start ends' ((Shown) -and $again.ExitCode -eq 0) "visible: $([Input]::IsWindowVisible($hwnd)), second start's exit code: $($again.ExitCode)"
        Check 'tray: the window comes back as it was' { (Open) -like "*$agenda*" } { Open }
    }
    # Every change fails, as with no connection: what was shown must come back.
    '--demo --demo-offline' = {
        Click (Row $booking) 'an unread message'
        Check 'offline: clicked message opens and stays open' (Steady $booking) (Open)
        Check 'offline: it goes back to unread' { Unread (Open) } { Open }
        Check 'offline: unread count stays 2' { (Count 'All inboxes') -eq 2 } { Count 'All inboxes' }
        # ponytail: the status bar's "did not go through" is not checked: UI Automation cannot see the status bar yet
        Click (Named 'Flag') 'Flag'
        Check 'offline: Flag leaves it unflagged and open' { (Open) -notmatch ', flagged$' -and (Steady $booking) } { Open }
        Click (Named 'Delete') 'Delete'
        Check 'offline: Delete puts it back' { $null -ne (Row $booking) } ''
        Check 'offline: and opens it again' (Steady $booking) (Open)
        Click (Row $quote) 'a read message'
        Check 'offline: the next click opens that one and it stays' (Steady $quote) (Open)

        # A send that fails keeps everything typed; closing it then asks before throwing it away.
        Click (Named 'New mail') 'New mail'
        Compose 'New message' | Out-Null
        Click (Field 'To') 'To'; Typed 'ana@example.com'
        Click (Field 'Subject') 'Subject'; Typed 'Kit order'
        Click (Named 'Message body') 'the message body'; Typed 'Forty tops, please.'
        Click (Named 'Send') 'Send'
        Check 'offline: after its wait, it says it was not sent' (Says 'Not sent:' 40) ((Texts) -join ' | ')
        Check 'offline: a failed send leaves the window open, as typed, to change' ([Input]::IsWindow($hwnd) -and (Value 'To') -eq 'ana@example.com' -and (Value 'Subject') -eq 'Kit order' -and (Field 'To').Current.IsEnabled) "To: $(Value 'To'), Subject: $(Value 'Subject')"
        Click (Named 'Discard message') 'Discard'
        Check 'offline: Discard asks first' { [Input]::IsWindow($hwnd) -and $null -ne (Named 'Discard') } ''
        Click (Named 'Discard') 'Discard, in the question'
        Check 'offline: and closes once you say Discard' (Shut) ''
        Main
    }
    # A sample message comes in every 2 seconds while the window is not in front (--demo-arrivals). The count of new mail
    # goes on the taskbar button and in the window title; the test reads the title.
    '--demo --demo-arrivals' = {
        $new = 'New booking request'
        function Arrived { @(Rows | Where-Object { $_.Current.Name -like "*$new*" }).Count }
        Front
        Start-Sleep -Milliseconds 500
        Check 'badge: none while Mailroom is in front' ($win.Current.Name -eq 'Mailroom') $win.Current.Name
        $before = Arrived
        [Input]::ShowWindow($hwnd, 6) | Out-Null  # minimise: Mailroom is no longer in front
        Start-Sleep -Seconds 5
        $title = $win.Current.Name
        Check 'badge: mail that came in meanwhile is counted' ($title -match '^Mailroom \((\d) new\)$' -and [int]$Matches[1] -ge 2) $title
        Check 'badge: the count matches the new unread mail' ($title -eq "Mailroom ($((Arrived) - $before) new)") "$title, $((Arrived) - $before) arrived"
        [Input]::ShowWindow($hwnd, 9) | Out-Null  # restore
        Front
        Start-Sleep -Milliseconds 800
        Check 'badge: switching back to Mailroom clears it' { $win.Current.Name -eq 'Mailroom' } { $win.Current.Name }
        Check 'badge: the new mail is in the list, unread' (Unread (Row $new).Current.Name) (Row $new).Current.Name

        # The unread mail on top (what came in, then Agenda and booking), clicked one after another quickly, while the rows
        # below are filmed: each clicked row turns read in place, so nothing below it moves.
        $quick = @(Rows | Where-Object { Unread $_.Current.Name })
        $wr = New-Object Frames+R; [Frames]::GetWindowRect($hwnd, [ref]$wr) | Out-Null
        $list = (Named 'Messages').Current.BoundingRectangle; $top = $quick[-1].Current.BoundingRectangle.Bottom + 3
        $below = [System.Drawing.Rectangle[]]@(New-Object System.Drawing.Rectangle ([int]($list.X - $wr.L)), ([int]($top - $wr.T)), ([int]$list.Width), ([int]($list.Bottom - $top - 4)))
        $film = [powershell]::Create().AddScript({ param($h, $a, $d) [Frames]::Changes($h, $a, 2500, $d) }).AddArgument($hwnd).AddArgument($below).AddArgument($FramesTo)
        $job = $film.BeginInvoke()
        foreach ($r in $quick) { Click $r 'an unread message, quickly' -Quick }
        $jumps = $film.EndInvoke($job)[0]; $film.Dispose()
        Check "quick clicks: $($quick.Count) unread messages clicked, the rows below hold still" ($quick.Count -ge 4 -and $jumps -eq 0) "$($quick.Count) clicked, $jumps changes below"
        Start-Sleep -Milliseconds 800
        Check 'quick clicks: every one of them is read' { @(Rows | Where-Object { Unread $_.Current.Name }).Count -eq 0 } { (Rows | ForEach-Object { $_.Current.Name }) -join ' | ' }
    }
}

# Other mail (IMAP), only when a test server is given (README: Test server): signs in through the box, a wrong password
# first, and opens the server's mail. The check program runs first and leaves its sample mail on the server.
if ($env:MAILROOM_IMAP_TEST) {
    $imapServer, $imapUser, $imapPassword = $env:MAILROOM_IMAP_TEST -split ' '
    Remove-Item (Join-Path ([IO.Path]::GetTempPath()) 'mailroom-demo-imap') -Recurse -Force -ErrorAction SilentlyContinue
    dotnet run --project (Join-Path $root 'check') | Out-Null
    if ($LASTEXITCODE) { throw 'The checks failed, so the IMAP test server has no sample mail' }
    $tests['--demo --demo-imap'] = {
        $fixtures = 'Fixtures for May'
        function Type-Into($field, $text) { Click (Field $field) $field; Typed '^a'; Typed ($text -replace '([+^%~(){}\[\]])', '{$1}') }
        Click (Named 'Add account') 'Add account'
        Click (MenuItem 'Other mail (IMAP)') 'Other mail (IMAP)'
        Check 'imap: the sign-in box opens' ($null -ne (Field 'Email address')) ''
        Type-Into 'Email address' $imapUser; Type-Into 'Password' 'wrong'; Type-Into 'Mail server' $imapServer; Type-Into 'Your name' 'Tester'
        Click (Named 'Sign in') 'Sign in'
        for ($i = 0; $i -lt 3 -and -not (Says 'The server did not accept'); $i++) { }  # the server waits a little after a wrong password
        Check 'imap: a wrong password is refused, the box stays' ((Says 'The server did not accept') -and $null -ne (Field 'Email address')) ((Texts) -join ' | ')
        Type-Into 'Password' $imapPassword
        Click (Named 'Sign in') 'Sign in'
        for ($i = 0; $i -lt 20 -and $null -ne (Field 'Email address'); $i++) { Start-Sleep -Milliseconds 300 }
        Check 'imap: the right one signs in and the box closes' ($null -eq (Field 'Email address')) ((Texts) -join ' | ')
        Check 'imap: the account shows, marked IMAP' ($null -ne (Folder "$imapUser, IMAP")) ''
        for ($i = 0; $i -lt 30 -and $null -eq (Row $fixtures); $i++) { Start-Sleep -Milliseconds 500 }
        Check 'imap: its mail comes into All inboxes, unread' ((Row $fixtures) -and (Unread (Row $fixtures).Current.Name)) "$((Row $fixtures).Current.Name)"
        Click (Row $fixtures) $fixtures
        Check 'imap: it opens' ((Open) -like "*$fixtures*") (Open)
        Start-Sleep -Seconds 2
        Check 'imap: opening marks it read' (-not (Unread (Row $fixtures).Current.Name)) (Row $fixtures).Current.Name
        Start-Sleep -Seconds 16  # the next sync reads the server's flags
        Check 'imap: still read after the next sync, so the server has it' (-not (Unread (Row $fixtures).Current.Name)) (Row $fixtures).Current.Name
    }
}

# A folder of its own for the files the test attaches and saves, removed at the end.
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('mailroom-ui-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory $scratch | Out-Null
$sizes = Join-Path $scratch 'sizes.csv'
[IO.File]::WriteAllText($sizes, "size,count`nS,10`nM,20`n")  # 21 bytes

foreach ($mode in $tests.Keys) {
    Write-Host "-- Mailroom.exe $mode"
    Get-ChildItem $data -Filter 'demo.db*' -ErrorAction SilentlyContinue | Remove-Item  # a fresh sample mailbox each time
    $proc = Start-Process $exe -ArgumentList $mode -PassThru
    for ($i = 0; $i -lt 40 -and $proc.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 250; $proc.Refresh() }
    $hwnd = $proc.MainWindowHandle
    try {
        if ($hwnd -eq 0) { throw 'The Mailroom window did not open' }
        Start-Sleep -Seconds 4
        $win = $main = $A::FromHandle($hwnd); $mainHwnd = $hwnd
        & $tests[$mode]
        Check 'app still running' (-not $proc.HasExited) ''
    }
    catch { $failed++; Write-Host "STOPPED  $($_.Exception.Message)"; Shot "stopped $mode" }
    finally {
        if (-not $proc.HasExited) { Start-Process $exe '--demo --quit' -Wait; $proc.WaitForExit(8000) | Out-Null }
        Check '--quit ends it cleanly'($proc.HasExited -and $proc.ExitCode -eq 0) $(if ($proc.HasExited) { 'exit code 0x{0:X}' -f $proc.ExitCode } else { 'still running' })
        if (-not $proc.HasExited) { $proc.Kill(); $proc.WaitForExit(5000) | Out-Null }
    }
}

Remove-Item $scratch -Recurse -Force
Write-Host $(if ($failed) { "$failed check(s) failed" } else { 'All checks passed' })
exit [int]($failed -gt 0)
