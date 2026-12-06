using System.Windows.Interop;

namespace SharpAgent.Ui;

public static class WindowEffects
{
    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWA_BORDER_COLOR = 34, DWMWCP_ROUND = 2;
    const uint FLASHW_TRAY = 0x2, FLASHW_TIMERNOFG = 0xC, WDA_EXCLUDEFROMCAPTURE = 0x11;

    [StructLayout(LayoutKind.Sequential)]
    struct FlashInfo
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Flags, Count, Timeout;
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    static extern bool FlashWindowEx(ref FlashInfo info);

    [DllImport("user32.dll")]
    static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    internal static void ExcludeFromCapture(nint window) => SetWindowDisplayAffinity(window, WDA_EXCLUDEFROMCAPTURE);

    internal sealed class CaptureScope : IDisposable
    {
        const int CallWndProc = 4, ShowWindow = 0x0018, WindowPosChanging = 0x0046, DestroyWindow = 0x0082;
        const uint ShowPosition = 0x0040, RootWindow = 2;
        readonly Dictionary<nint, uint> _affinities = [];
        readonly WindowHook _callback;
        nint _hook;

        public CaptureScope()
        {
            uint thread = GetCurrentThreadId();
            _callback = OnMessage;
            _hook = SetWindowsHookEx(CallWndProc, _callback, 0, thread);
            if (_hook == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            EnumThreadWindows(thread, (window, _) =>
            {
                if (IsWindowVisible(window)) Protect(window);
                return true;
            }, 0);
        }

        nint OnMessage(int code, nint wParam, nint lParam)
        {
            if (code >= 0)
            {
                var message = Marshal.PtrToStructure<WindowMessage>(lParam);
                if (message.Id == DestroyWindow) _affinities.Remove(message.Window);
                else if (message.Id == ShowWindow && message.WParam != 0 || message.Id == WindowPosChanging &&
                    (Marshal.PtrToStructure<WindowPosition>(message.LParam).Flags & ShowPosition) != 0) Protect(message.Window);
            }
            return CallNextHookEx(0, code, wParam, lParam);
        }

        void Protect(nint window)
        {
            if (GetAncestor(window, RootWindow) != window || _affinities.ContainsKey(window)) return;
            GetWindowDisplayAffinity(window, out uint affinity);
            if (affinity == WDA_EXCLUDEFROMCAPTURE) return;
            _affinities.Add(window, affinity);
            if (!SetWindowDisplayAffinity(window, WDA_EXCLUDEFROMCAPTURE)) _affinities.Remove(window);
        }

        public void Dispose()
        {
            if (_hook == 0) return;
            UnhookWindowsHookEx(_hook);
            _hook = 0;
            foreach (var (window, affinity) in _affinities) SetWindowDisplayAffinity(window, affinity);
            _affinities.Clear();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WindowMessage
        {
            public nint LParam, WParam;
            public uint Id;
            public nint Window;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct WindowPosition
        {
            public nint Window, After;
            public int X, Y, Width, Height;
            public uint Flags;
        }

        delegate nint WindowHook(int code, nint wParam, nint lParam);
        delegate bool WindowVisitor(nint window, nint data);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, WindowVisitor visit, nint data);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
        [DllImport("user32.dll")] static extern nint GetAncestor(nint window, uint flags);
        [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
        [DllImport("user32.dll", SetLastError = true)] static extern nint SetWindowsHookEx(int kind, WindowHook hook, nint module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
        [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    }

    public static void CompletionSound()
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                Console.Beep(880, 70);
                Console.Beep(1175, 110);
            }
            catch { }
        });
    }

    public static void Flash(Window window)
    {
        if (window.IsActive) return;
        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(), Hwnd = new WindowInteropHelper(window).Handle, Flags = FLASHW_TRAY | FLASHW_TIMERNOFG,
        };
        FlashWindowEx(ref info);
    }

    public static void ApplyFrame(Window window, Color border)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        Set(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, Theme.IsLight ? 0 : 1);
        Set(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND);
        Set(hwnd, DWMWA_BORDER_COLOR, border.R | (border.G << 8) | (border.B << 16));
    }

    static void Set(IntPtr hwnd, int attribute, int value) => DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int));
}
