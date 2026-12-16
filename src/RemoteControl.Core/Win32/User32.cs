using System.Runtime.InteropServices;
using static RemoteControl.Core.Win32.Win32Types;

namespace RemoteControl.Core.Win32;

/// <summary>user32.dll (и пара функций kernel32): ввод, курсор, мониторы, рабочие столы.</summary>
public static partial class User32
{
    private const string Dll = "user32.dll";

    /// <summary>Функции, которые нужны рядом с user32, но живут в kernel32.</summary>
    private const string Kernel = "kernel32.dll";

    // ------------------------------------------------------------ ввод

    [DllImport(Dll, SetLastError = true)]
    public static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [DllImport(Dll, SetLastError = true)]
    public static extern uint SendInput(uint nInputs, ref INPUT pInputs, int cbSize);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool BlockInput([MarshalAs(UnmanagedType.Bool)] bool fBlockIt);

    [DllImport(Dll, SetLastError = true)]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, IntPtr dwExtraInfo);

    [DllImport(Dll, SetLastError = true)]
    public static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, IntPtr dwExtraInfo);

    [DllImport(Dll, SetLastError = true)]
    public static extern ushort MapVirtualKey(uint uCode, uint uMapType);

    public const uint MAPVK_VK_TO_VSC = 0;
    public const uint MAPVK_VSC_TO_VK = 1;
    public const uint MAPVK_VK_TO_VSC_EX = 4;

    [DllImport(Dll)]
    public static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport(Dll)]
    public static extern int GetKeyNameText(int lParam, System.Text.StringBuilder lpString, int cchSize);

    // ------------------------------------------------------------ система и координаты

    [DllImport(Dll)]
    public static extern int GetSystemMetrics(int nIndex);

    [DllImport(Dll)]
    public static extern IntPtr GetDesktopWindow();

    [DllImport(Dll)]
    public static extern IntPtr GetForegroundWindow();

    [DllImport(Dll)]
    public static extern IntPtr WindowFromPoint(POINT point);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool SetCursorPos(int x, int y);

    // ------------------------------------------------------------ курсор для отрисовки

    [DllImport(Dll, SetLastError = true)]
    public static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr CopyIcon(IntPtr hIcon);

    [DllImport(Dll)]
    public static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    /// <summary>Стандартный курсор системы: <c>LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW)</c>.</summary>
    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr cursorName);


    [StructLayout(LayoutKind.Sequential)]
    public struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    // ------------------------------------------------------------ мониторы

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport(Dll)]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport(Dll)]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    // ------------------------------------------------------------ рабочие столы

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr OpenInputDesktop(uint dwFlags, [MarshalAs(UnmanagedType.Bool)] bool fInherit,
        uint dwDesiredAccess);

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr OpenDesktop(string lpszDesktop, uint dwFlags,
        [MarshalAs(UnmanagedType.Bool)] bool fInherit, uint dwDesiredAccess);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool SwitchDesktop(IntPtr hDesktop);

    [DllImport(Dll, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, System.Text.StringBuilder pvInfo,
        int nLength, out int lpnLengthNeeded);

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr OpenWindowStation(string lpszWinSta, [MarshalAs(UnmanagedType.Bool)] bool fInherit,
        uint dwDesiredAccess);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool CloseWindowStation(IntPtr hWinSta);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool SetProcessWindowStation(IntPtr hWinSta);

    // ------------------------------------------------------------ DC и рисование

    [DllImport(Dll)]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport(Dll)]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport(Dll)]
    public static extern IntPtr GetWindowDC(IntPtr hWnd);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth,
        uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    // ------------------------------------------------------------ горячие клавиши и сообщения

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport(Dll)]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    public const int WH_KEYBOARD_LL = 13;
    public const int WH_MOUSE_LL = 14;
    public const int LLKHF_EXTENDED = 0x01;
    public const int LLKHF_INJECTED = 0x10;
    public const int LLKHF_ALTDOWN = 0x20;
    public const int LLKHF_UP = 0x80;
    public const int LLMHF_INJECTED = 0x01;

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr CreateWindowEx(int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax,
        uint wRemoveMsg);

    [DllImport(Dll)]
    public static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport(Dll)]
    public static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport(Dll)]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport(Dll)]
    public static extern bool ScreenToClient(IntPtr hWnd, ref POINT point);

    /// <summary>Сведения о потоке интерфейса: окно в фокусе и активное окно — нужно, чтобы
    /// отправить сообщения туда, где на защищённом рабочем столе находится ввод.</summary>
    [DllImport(Dll, SetLastError = true)]
    public static extern bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);

    [DllImport(Dll)]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport(Dll, CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder className, int maxCount);


    /// <summary>Текущее состояние клавиатуры потока: Shift, Ctrl, Alt, Caps — по нему считается символ.</summary>
    [DllImport(Dll)]
    public static extern bool GetKeyboardState(byte[] keyboardState);

    /// <summary>
    /// Физическое состояние клавиши, независимо от очереди ввода потока. Нужно потому, что при
    /// перехвате клавиш мы их подавляем локально, и состояние клавиатуры потока не обновляется —
    /// GetKeyboardState продолжал считать Shift отпущенным, а символы уходили строчными.
    /// Старший бит — клавиша нажата.
    /// </summary>
    [DllImport(Dll)]
    public static extern short GetAsyncKeyState(int virtualKey);

    /// <summary>Состояние клавиши в очереди потока; младший бит у Caps Lock — включён.</summary>
    [DllImport(Dll)]
    public static extern short GetKeyState(int virtualKey);

    /// <summary>Сколько раскладок установлено у пользователя (или сколько поместилось в список).</summary>
    [DllImport(Dll)]
    public static extern int GetKeyboardLayoutList(int count, [Out] IntPtr[]? layouts);

    /// <summary>Делает раскладку активной для вызывающего потока.</summary>
    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr ActivateKeyboardLayout(IntPtr layout, uint flags);

    /// <summary>Загружает раскладку по идентификатору (например, «00000409» — английская США).</summary>
    [DllImport(Dll, CharSet = CharSet.Unicode)]
    public static extern IntPtr LoadKeyboardLayout(string layoutId, uint flags);

    /// <summary>Клавиша и состояние Shift/Caps → символ в указанной раскладке.</summary>
    [DllImport(Dll, CharSet = CharSet.Unicode)]
    public static extern int ToUnicodeEx(uint virtualKey, uint scanCode, byte[] keyboardState,
        [Out] char[] buffer, int bufferSize, uint flags, IntPtr layout);

    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [DllImport(Dll, SetLastError = true)]
    public static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    // GetCurrentThreadId — функция kernel32, а не user32. Объявленная от user32,
    // она давала EntryPointNotFoundException при первом же вызове: привязка потока
    // к входному рабочему столу (DesktopAccess) падала и агент завершался при старте.
    [DllImport(Kernel, ExactSpelling = true)]
    public static extern uint GetCurrentThreadId();

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    public const uint WM_QUIT = 0x0012;
    public const uint WM_APP = 0x8000;
    public const uint WM_INPUT_QUIT = WM_APP + 1;
    public const uint PM_REMOVE = 0x0001;
    public const uint PM_NOREMOVE = 0x0000;

    [DllImport(Dll, SetLastError = true)]
    public static extern bool LockWorkStation();

    [DllImport(Dll, SetLastError = true)]
    public static extern bool ExitWindowsEx(uint uFlags, uint dwReason);

    public const uint EWX_LOGOFF = 0x00000000;
    public const uint EWX_SHUTDOWN = 0x00000001;
    public const uint EWX_REBOOT = 0x00000002;
    public const uint EWX_FORCE = 0x00000004;
    public const uint EWX_POWEROFF = 0x00000008;
    public const uint EWX_FORCEIFHUNG = 0x00000010;

    [DllImport(Dll, SetLastError = true)]
    public static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool CloseClipboard();

    [DllImport(Dll, SetLastError = true)]
    public static extern bool EmptyClipboard();

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool IsClipboardFormatAvailable(uint format);

    public const uint CF_UNICODETEXT = 13;
}
