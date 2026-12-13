using System.Runtime.InteropServices;

namespace Mailroom;

// The badge on Mailroom's taskbar button: the overlay icon taskbar buttons have had since Windows 7 (ITaskbarList3).
// It works without an app package, which the newer badge API needs.
static class Taskbar
{
    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList3
    {
        // ITaskbarList, ITaskbarList2 and ITaskbarList3 in vtable order, up to the one method used.
        void HrInit(); void AddTab(nint h); void DeleteTab(nint h); void ActivateTab(nint h); void SetActiveAlt(nint h);
        void MarkFullscreenWindow(nint h, int full);
        void SetProgressValue(nint h, ulong done, ulong total); void SetProgressState(nint h, int flags);
        void RegisterTab(nint tab, nint main); void UnregisterTab(nint tab); void SetTabOrder(nint tab, nint before); void SetTabActive(nint tab, nint main, uint reserved);
        void ThumbBarAddButtons(nint h, uint n, nint buttons); void ThumbBarUpdateButtons(nint h, uint n, nint buttons); void ThumbBarSetImageList(nint h, nint images);
        void SetOverlayIcon(nint h, nint icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
    }

    [ComImport, Guid("56fdf344-fd6d-11d0-958a-006097c9a090")] class TaskbarList { }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint LoadImage(nint inst, string name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint h);

    static ITaskbarList3? list;
    // ponytail: badge icons stay loaded, at most 10 per display scale; free them if scale changes turn out to be common
    static readonly Dictionary<string, nint> icons = [];

    // n new messages on the window's taskbar button: 1 to 9, then 9+. 0 takes the badge away.
    // ponytail: if Explorer restarts the badge is gone until the count next changes; listen for TaskbarButtonCreated if that matters
    public static void Badge(nint window, int n)
    {
        try
        {
            if (list == null) { list = (ITaskbarList3)new TaskbarList(); list.HrInit(); }
            if (n <= 0) { list.SetOverlayIcon(window, 0, null); return; }
            var file = n > 9 ? "Badge9plus.ico" : $"Badge{n}.ico";
            var size = GetSystemMetricsForDpi(49, GetDpiForWindow(window)); // SM_CXSMICON: overlays are drawn at the small icon size
            if (!icons.TryGetValue(file + size, out var icon))
                icons[file + size] = icon = LoadImage(0, Path.Combine(AppContext.BaseDirectory, "Assets", file), 1, size, size, 0x10); // IMAGE_ICON, LR_LOADFROMFILE
            list.SetOverlayIcon(window, icon, n == 1 ? "1 new message" : $"{n} new messages");
        }
        catch (COMException) { } // no taskbar right now: the next change of count tries again
    }

    // The icon in the notification area, there while Mailroom runs: click it to open the window, right-click it for Open
    // Mailroom and Quit Mailroom. Its tooltip is the window title, so it shows the count of new mail too.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyIconData
    {
        public int Size; public nint Window; public uint Id, Flags, Message; public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags; public Guid Item; public nint BalloonIcon;
    }

    delegate nint SubclassProc(nint h, uint msg, nint w, nint l, nint id, nint data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint h, SubclassProc proc, nint id, nint data);
    [DllImport("comctl32.dll")] static extern nint DefSubclassProc(nint h, uint msg, nint w, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenu(nint menu, uint flags, nint id, string text);
    [DllImport("user32.dll")] static extern bool SetMenuDefaultItem(nint menu, uint item, uint byPosition);
    [DllImport("user32.dll")] static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint h, nint rect);
    [DllImport("user32.dll")] static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out long point);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint h);

    const uint TrayClicked = 0x8001; // WM_APP + 1: the message the icon sends the window
    static NotifyIconData tray;
    static SubclassProc? proc; // held here so it is not collected while Windows still calls it

    public static void Tray(nint window, Action open, Action quit)
    {
        var restarted = RegisterWindowMessage("TaskbarCreated"); // Explorer started again, with an empty notification area
        proc = (h, msg, w, l, _, _) =>
        {
            if (msg == restarted) Shell_NotifyIcon(0, ref tray); // NIM_ADD
            else if (msg == TrayClicked && l == 0x202) open(); // WM_LBUTTONUP
            else if (msg == TrayClicked && l == 0x205) // WM_RBUTTONUP
            {
                var menu = CreatePopupMenu();
                AppendMenu(menu, 0, 1, "Open Mailroom");
                AppendMenu(menu, 0, 2, "Quit Mailroom");
                SetMenuDefaultItem(menu, 1, 0);
                GetCursorPos(out var at);
                SetForegroundWindow(h); // without it the menu stays open after a click elsewhere
                var picked = TrackPopupMenu(menu, 0x102, (int)at, (int)(at >> 32), 0, h, 0); // TPM_RETURNCMD | TPM_RIGHTBUTTON
                DestroyMenu(menu);
                if (picked == 1) open(); else if (picked == 2) quit();
            }
            return DefSubclassProc(h, msg, w, l);
        };
        SetWindowSubclass(window, proc, 1, 0);
        var size = GetSystemMetricsForDpi(49, GetDpiForWindow(window)); // SM_CXSMICON, as for the badge
        tray = new()
        {
            Size = Marshal.SizeOf<NotifyIconData>(), Window = window, Id = 1, Flags = 7, Message = TrayClicked, Tip = "Mailroom", // NIF_MESSAGE | NIF_ICON | NIF_TIP
            Icon = LoadImage(0, Path.Combine(AppContext.BaseDirectory, "Assets", "Mailroom.ico"), 1, size, size, 0x10),
        };
        Shell_NotifyIcon(0, ref tray);
    }

    public static void TrayTip(string tip)
    {
        if (tray.Window == 0 || tray.Tip == tip) return;
        tray.Tip = tip;
        Shell_NotifyIcon(1, ref tray); // NIM_MODIFY
    }

    public static void TrayGone() => Shell_NotifyIcon(2, ref tray); // NIM_DELETE
}
