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
}
