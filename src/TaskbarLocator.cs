using Uia = System.Windows.Automation;

namespace JuiceBar;

internal sealed record Taskbar(IntPtr Handle, bool IsPrimary, string DeviceName);

// Right = left edge of the tray (or clock on secondary taskbars); Left = right edge of the last app button.
internal readonly record struct Anchor(int Right, int Left);

internal static class TaskbarLocator
{
    public static List<Taskbar> Enumerate()
    {
        var list = new List<Taskbar>();
        IntPtr primary = Native.FindWindowW("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero) list.Add(new Taskbar(primary, true, Screen.FromHandle(primary).DeviceName));
        IntPtr h = IntPtr.Zero;
        while ((h = Native.FindWindowExW(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            list.Add(new Taskbar(h, false, Screen.FromHandle(h).DeviceName));
        return list;
    }

    private static readonly Uia.Condition Interesting = new Uia.OrCondition(
        new Uia.PropertyCondition(Uia.AutomationElement.ClassNameProperty, "Taskbar.TaskListButtonAutomationPeer"),
        new Uia.PropertyCondition(Uia.AutomationElement.AutomationIdProperty, "SystemTrayIcon"),
        new Uia.PropertyCondition(Uia.AutomationElement.AutomationIdProperty, "NotifyItemIcon"));

    // Cross-process UI Automation: call only from a background thread, because the strip window
    // answers UIA queries on the UI thread.
    public static Anchor? Locate(IntPtr taskbar)
    {
        try
        {
            var root = Uia.AutomationElement.FromHandle(taskbar);
            int right = int.MaxValue, left = int.MinValue;
            foreach (Uia.AutomationElement e in root.FindAll(Uia.TreeScope.Descendants, Interesting))
            {
                var r = e.Current.BoundingRectangle;
                if (r.IsEmpty || r.Width <= 0) continue;
                if (e.Current.ClassName == "Taskbar.TaskListButtonAutomationPeer")
                    left = Math.Max(left, (int)r.Right);
                else
                    right = Math.Min(right, (int)r.Left);
            }
            if (right == int.MaxValue) return null;
            Native.GetWindowRect(taskbar, out RECT tb);
            return new Anchor(right, left == int.MinValue ? tb.Left : left);
        }
        catch (Exception) { return null; }
    }
}
