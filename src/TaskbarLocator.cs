using System.Runtime.InteropServices;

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
        if (primary != IntPtr.Zero) list.Add(new Taskbar(primary, true, Monitors.DeviceName(primary)));
        IntPtr h = IntPtr.Zero;
        while ((h = Native.FindWindowExW(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            list.Add(new Taskbar(h, false, Monitors.DeviceName(h)));
        return list;
    }

    private const string AppButtonClass = "Taskbar.TaskListButtonAutomationPeer";

    // Cross-process UI Automation: call only from a background thread, because the strip window
    // answers UIA queries on the UI thread.
    public static Anchor? Locate(IntPtr taskbar)
    {
        try
        {
            int right = int.MaxValue, left = int.MinValue;
            foreach (var (cls, r) in Uia.FindInteresting(taskbar))
            {
                if (r.Width <= 0) continue;
                if (cls == AppButtonClass) left = Math.Max(left, r.Right);
                else right = Math.Min(right, r.Left);
            }
            if (right == int.MaxValue) return null;
            Native.GetWindowRect(taskbar, out RECT tb);
            return new Anchor(right, left == int.MinValue ? tb.Left : left);
        }
        catch (Exception) { return null; }
    }

    // Native UI Automation through its COM vtables (IUIAutomation, IUIAutomationElement,
    // IUIAutomationElementArray, as laid out in UIAutomationClient.h).
    private static unsafe class Uia
    {
        private static readonly Guid ClsidCUIAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
        private static readonly Guid IidIUIAutomation = new("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE");
        private const int ClassNamePropertyId = 30012, AutomationIdPropertyId = 30011, TreeScopeDescendants = 4;
        private const ushort VT_BSTR = 8;

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct VARIANT
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr ptr;
        }

        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint coinit);
        [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr ppv);
        [DllImport("oleaut32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SysAllocString(string s);
        [DllImport("oleaut32.dll")] private static extern void SysFreeString(IntPtr bstr);

        private static readonly object Gate = new();
        private static IntPtr _automation, _condition;
        [ThreadStatic] private static bool _comReady;

        private static IntPtr Slot(IntPtr obj, int index) => (*(IntPtr**)obj)[index];

        private static void Release(IntPtr obj)
        {
            if (obj != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(obj, 2))(obj);
        }

        private static void Check(int hr)
        {
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        }

        // App buttons (by class) and tray icons (by automation ID), with their screen rectangles.
        public static List<(string ClassName, RECT Bounds)> FindInteresting(IntPtr hwnd)
        {
            EnsureReady();
            var result = new List<(string, RECT)>();
            IntPtr root = IntPtr.Zero, array = IntPtr.Zero;
            try
            {
                // IUIAutomation::ElementFromHandle (6), IUIAutomationElement::FindAll (6)
                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(_automation, 6))(_automation, hwnd, &root));
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, IntPtr*, int>)Slot(root, 6))(root, TreeScopeDescendants, _condition, &array));
                if (array == IntPtr.Zero) return result;
                int count;
                // IUIAutomationElementArray::get_Length (3), GetElement (4)
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(array, 3))(array, &count));
                for (int i = 0; i < count; i++)
                {
                    IntPtr element = IntPtr.Zero;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Slot(array, 4))(array, i, &element) < 0) continue;
                    try
                    {
                        RECT r;
                        IntPtr bstr = IntPtr.Zero;
                        // IUIAutomationElement::get_CurrentClassName (30), get_CurrentBoundingRectangle (43)
                        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(element, 30))(element, &bstr) < 0) continue;
                        string cls = bstr == IntPtr.Zero ? "" : Marshal.PtrToStringBSTR(bstr);
                        SysFreeString(bstr);
                        if (((delegate* unmanaged[Stdcall]<IntPtr, RECT*, int>)Slot(element, 43))(element, &r) < 0) continue;
                        result.Add((cls, r));
                    }
                    finally { Release(element); }
                }
            }
            finally
            {
                Release(array);
                Release(root);
            }
            return result;
        }

        private static void EnsureReady()
        {
            if (!_comReady)
            {
                CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */); // S_FALSE or RPC_E_CHANGED_MODE are fine
                _comReady = true;
            }
            lock (Gate)
            {
                if (_automation != IntPtr.Zero) return;
                Check(CoCreateInstance(ClsidCUIAutomation, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, IidIUIAutomation, out var automation));
                IntPtr a = PropertyCondition(automation, ClassNamePropertyId, AppButtonClass);
                IntPtr b = PropertyCondition(automation, AutomationIdPropertyId, "SystemTrayIcon");
                IntPtr c = PropertyCondition(automation, AutomationIdPropertyId, "NotifyItemIcon");
                IntPtr ab = OrCondition(automation, a, b), abc = OrCondition(automation, ab, c);
                Release(a); Release(b); Release(c); Release(ab);
                _condition = abc;
                _automation = automation;
            }
        }

        // IUIAutomation::CreatePropertyCondition (23)
        private static IntPtr PropertyCondition(IntPtr automation, int property, string value)
        {
            var v = new VARIANT { vt = VT_BSTR, ptr = SysAllocString(value) };
            try
            {
                IntPtr cond;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int, VARIANT, IntPtr*, int>)Slot(automation, 23))(automation, property, v, &cond));
                return cond;
            }
            finally { SysFreeString(v.ptr); }
        }

        // IUIAutomation::CreateOrCondition (28)
        private static IntPtr OrCondition(IntPtr automation, IntPtr first, IntPtr second)
        {
            IntPtr cond;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Slot(automation, 28))(automation, first, second, &cond));
            return cond;
        }
    }
}
