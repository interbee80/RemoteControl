using System.Runtime.InteropServices;
using static RemoteControl.Core.Win32.Win32Types;

namespace RemoteControl.Core.Win32;

/// <summary>advapi32.dll + kernel32.dll: токены, привилегии, запуск процессов в сессии.</summary>
public static class AdvApi32
{
    private const string Dll = "advapi32.dll";
    private const string Kernel = "kernel32.dll";

    [DllImport(Dll, SetLastError = true)]
    public static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool DuplicateTokenEx(IntPtr hExistingToken, uint dwDesiredAccess,
        IntPtr lpTokenAttributes, int impersonationLevel, int tokenType, out IntPtr phNewToken);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        ref int tokenInformation, int tokenInformationLength);

    [DllImport(Dll, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessAsUser(IntPtr hToken, string? lpApplicationName, string lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport(Dll, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessWithTokenW(IntPtr hToken, uint dwLogonFlags, string? lpApplicationName,
        string lpCommandLine, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    // CreateProcessW — функция kernel32, а не advapi32.
    [DllImport(Kernel, SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern bool CreateProcessW(string? lpApplicationName, string lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport(Dll, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation,
        int tokenInformationLength, out int returnLength);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool ImpersonateLoggedOnUser(IntPtr hToken);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool RevertToSelf();

    [DllImport(Kernel)]
    public static extern IntPtr GetCurrentProcess();

    [DllImport(Kernel)]
    public static extern IntPtr GetCurrentThread();

    [DllImport(Kernel, SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport(Kernel)]
    public static extern uint WTSGetActiveConsoleSessionId();

    [DllImport(Kernel, SetLastError = true)]
    public static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport(Kernel, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport(Kernel, SetLastError = true)]
    public static extern bool Wow64DisableWow64FsRedirection(out IntPtr oldValue);

    [DllImport(Kernel, SetLastError = true)]
    public static extern bool Wow64RevertWow64FsRedirection(IntPtr oldValue);

    [DllImport(Kernel, SetLastError = true)]
    public static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport(Kernel, SetLastError = true)]
    public static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport(Kernel, SetLastError = true)]
    public static extern bool GlobalUnlock(IntPtr hMem);

    public const uint GMEM_MOVEABLE = 0x0002;
}

/// <summary>wtsapi32.dll: сеансы терминалов и токен интерактивного пользователя.</summary>
public static class WtsApi32
{
    private const string Dll = "wtsapi32.dll";

    [DllImport(Dll, SetLastError = true)]
    public static extern bool WTSQueryUserToken(int sessionId, out IntPtr phToken);

    [DllImport(Dll, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool WTSEnumerateSessions(int hServer, int reserved, int version, out IntPtr ppSessionInfo,
        out int pCount);

    [DllImport(Dll, SetLastError = true)]
    public static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport(Dll, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId, int wtsInfoClass,
        out IntPtr ppBuffer, out int pBytesReturned);
}

/// <summary>sas.dll: программная генерация Ctrl+Alt+Del (Secure Attention Sequence).</summary>
public static class SasApi
{
    private const string Dll = "sas.dll";

    /// <summary>
    /// Отправляет SAS. fAsUser=false — вызов от имени службы/SYSTEM,
    /// именно этот вариант доступен нашему агенту.
    /// </summary>
    [DllImport(Dll, SetLastError = true, EntryPoint = "SendSAS")]
    public static extern void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);
}

/// <summary>shcore.dll: DPI мониторов.</summary>
public static class ShCore
{
    private const string Dll = "shcore.dll";

    [DllImport(Dll, SetLastError = true)]
    public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public const int MDT_EFFECTIVE_DPI = 0;
}

/// <summary>powrprof.dll: управление питанием (выключение/перезагрузка).</summary>
public static class PowrProf
{
    private const string Dll = "powrprof.dll";

    [DllImport(Dll, SetLastError = true)]
    public static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    private const string Adv = "advapi32.dll";

    [DllImport(Adv, SetLastError = true)]
    public static extern bool InitiateSystemShutdownEx(string? machineName, string? message, uint timeout,
        bool forceAppsClosed, bool rebootAfterShutdown, uint reason);
}
