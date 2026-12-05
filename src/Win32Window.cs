using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace JuiceBar;

// A plain Win32 window: one registered class per subclass name, messages routed to WndProc.
// Exceptions are logged and the message falls through to DefWindowProc, so a failure in a timer
// or a message never takes the app down.
internal abstract unsafe class Win32Window
{
    private static readonly Dictionary<IntPtr, Win32Window> Live = new();
    private static readonly HashSet<string> Registered = new();
    private static Win32Window? _creating;

    public IntPtr Handle { get; private set; }

    protected void Create(string className, string caption, int style, int exStyle, IntPtr parent, uint classStyle = 0)
    {
        IntPtr instance = Native.GetModuleHandleW(null);
        if (Registered.Add(className))
        {
            fixed (char* name = className)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    style = classStyle,
                    lpfnWndProc = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&StaticWndProc,
                    hInstance = instance,
                    hCursor = Native.LoadCursorW(IntPtr.Zero, Native.IDC_ARROW),
                    lpszClassName = (IntPtr)name,
                };
                if (Native.RegisterClassExW(ref wc) == 0)
                {
                    Registered.Remove(className);
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
            }
        }

        _creating = this;
        IntPtr h;
        try { h = Native.CreateWindowExW(exStyle, className, caption, style, 0, 0, 1, 1, parent, IntPtr.Zero, instance, IntPtr.Zero); }
        finally { _creating = null; }
        if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError());
        Handle = h;
        Live[h] = this;
    }

    // Returns a result to stop default processing, or null to let DefWindowProc handle the message.
    protected virtual IntPtr? WndProc(uint msg, IntPtr wParam, IntPtr lParam) => null;

    public void DestroyHandle()
    {
        IntPtr h = Handle;
        if (h == IntPtr.Zero) return;
        if (Native.IsWindow(h)) Native.DestroyWindow(h);
        Live.Remove(h);
        Handle = IntPtr.Zero;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (!Live.TryGetValue(hwnd, out var window) && _creating is { } c)
            {
                window = c;
                c.Handle = hwnd;
                Live[hwnd] = c;
            }
            if (window is not null)
            {
                if (msg == Native.WM_NCDESTROY)
                {
                    Live.Remove(hwnd);
                    window.Handle = IntPtr.Zero;
                }
                else if (window.WndProc(msg, wParam, lParam) is IntPtr result) return result;
            }
        }
        catch (Exception e) { Program.Log($"error: {e}"); }
        return Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public static void RunMessageLoop()
    {
        while (Native.GetMessageW(out MSG m, IntPtr.Zero, 0, 0) > 0)
        {
            Native.TranslateMessage(ref m);
            Native.DispatchMessageW(ref m);
        }
    }
}

// Runs posted callbacks (await continuations, background results) on the window's thread.
internal sealed class UiContext : SynchronizationContext
{
    public const uint WM_RUN = 0x8001; // WM_APP + 1
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly IntPtr _hwnd;
    private readonly int _threadId = Environment.CurrentManagedThreadId;

    public UiContext(IntPtr hwnd) => _hwnd = hwnd;

    public override void Post(SendOrPostCallback d, object? state)
    {
        if (!Native.IsWindow(_hwnd)) return;
        _queue.Enqueue((d, state));
        Native.PostMessageW(_hwnd, (int)WM_RUN, IntPtr.Zero, IntPtr.Zero);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (Environment.CurrentManagedThreadId == _threadId) { d(state); return; }
        using var done = new ManualResetEventSlim();
        Post(s => { try { d(s); } finally { done.Set(); } }, state);
        done.Wait();
    }

    public override SynchronizationContext CreateCopy() => this;

    public void Drain()
    {
        while (_queue.TryDequeue(out var item))
        {
            try { item.Callback(item.State); }
            catch (Exception e) { Program.Log($"error: {e}"); }
        }
    }
}

internal static class Monitors
{
    public static string DeviceName(IntPtr hwnd) =>
        Info(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST), out var mi) ? mi.Device : "";

    public static RECT Bounds(RECT r) =>
        Info(Native.MonitorFromRect(ref r, Native.MONITOR_DEFAULTTONEAREST), out var mi) ? mi.rcMonitor : r;

    private static bool Info(IntPtr monitor, out MONITORINFOEXW mi)
    {
        mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
        return monitor != IntPtr.Zero && Native.GetMonitorInfoW(monitor, ref mi);
    }
}
