using System.Runtime.InteropServices;

namespace RemoteControl.Server.Service;

/// <summary>Обёртка над Service Control Manager: установка, удаление, запуск и остановка службы.</summary>
internal static class Scm
{
    private const string AdvApi32 = "advapi32.dll";

    // ---------------------------------------------------------------- права и типы

    public const uint SC_MANAGER_CONNECT = 0x0001;
    public const uint SC_MANAGER_CREATE_SERVICE = 0x0002;
    public const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    public const uint SC_MANAGER_ALL_ACCESS = 0xF003F;

    public const uint SERVICE_QUERY_STATUS = 0x0004;
    public const uint SERVICE_START = 0x0010;
    public const uint SERVICE_STOP = 0x0020;
    public const uint SERVICE_CHANGE_CONFIG = 0x0002;
    public const uint SERVICE_INTERROGATE = 0x0080;
    public const uint SERVICE_ALL_ACCESS = 0xF01FF;

    public const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    public const uint SERVICE_AUTO_START = 0x00000002;
    public const uint SERVICE_DEMAND_START = 0x00000003;
    public const uint SERVICE_ERROR_NORMAL = 0x00000001;

    /// <summary>«Не менять» для ChangeServiceConfig: остальные параметры остаются как были.</summary>
    public const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;

    public const uint SERVICE_STOPPED = 0x00000001;
    public const uint SERVICE_START_PENDING = 0x00000002;
    public const uint SERVICE_STOP_PENDING = 0x00000003;
    public const uint SERVICE_RUNNING = 0x00000004;

    public const uint SERVICE_ACCEPT_STOP = 0x00000001;
    public const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    public const uint SERVICE_ACCEPT_SESSIONCHANGE = 0x00000080;

    public const uint SERVICE_CONTROL_STOP = 0x00000001;
    public const uint SERVICE_CONTROL_INTERROGATE = 0x00000004;
    public const uint SERVICE_CONTROL_SHUTDOWN = 0x00000005;
    public const uint SERVICE_CONTROL_SESSIONCHANGE = 0x0000000E;

    public const uint SERVICE_CONFIG_DESCRIPTION = 1;
    public const uint SERVICE_CONFIG_FAILURE_ACTIONS = 2;
    public const uint SERVICE_CONFIG_DELAYED_AUTO_START_INFO = 3;

    public const int SC_ACTION_RESTART = 1;
    public const int SC_ACTION_NONE = 0;

    public const int ERROR_SERVICE_ALREADY_RUNNING = 1056;
    public const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;
    public const int ERROR_SERVICE_EXISTS = 1073;
    public const int ERROR_SERVICE_MARKED_FOR_DELETE = 1072;
    public const int ERROR_INSUFFICIENT_BUFFER = 122;

    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SC_ACTION
    {
        public int Type;
        public uint Delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_FAILURE_ACTIONS
    {
        public uint dwResetPeriod;
        public string? lpRebootMsg;
        public string? lpCommand;
        public uint cActions;
        public IntPtr lpsaActions;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SERVICE_DESCRIPTION
    {
        public string lpDescription;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SERVICE_DELAYED_AUTO_START_INFO
    {
        public bool fDelayedAutostart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SERVICE_TABLE_ENTRY
    {
        public string? lpServiceName;
        public IntPtr lpServiceProc;
    }

    public delegate void ServiceMainCallback(int argc, IntPtr argv);

    public delegate uint HandlerExCallback(uint control, uint eventType, IntPtr eventData, IntPtr context);

    // ---------------------------------------------------------------- P/Invoke

    [DllImport(AdvApi32, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint access);

    [DllImport(AdvApi32, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateService(IntPtr scManager, string serviceName, string? displayName,
        uint desiredAccess, uint serviceType, uint startType, uint errorControl, string? binaryPathName,
        string? loadOrderGroup, IntPtr tagId, string? dependencies, string? serviceStartName, string? password);

    [DllImport(AdvApi32, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenService(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport(AdvApi32, SetLastError = true)]
    public static extern bool DeleteService(IntPtr service);

    [DllImport(AdvApi32, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool ChangeServiceConfig2(IntPtr service, uint infoLevel, ref SERVICE_DESCRIPTION info);

    [DllImport(AdvApi32, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool ChangeServiceConfig2(IntPtr service, uint infoLevel, ref SERVICE_FAILURE_ACTIONS info);

    [DllImport(AdvApi32, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool ChangeServiceConfig2(IntPtr service, uint infoLevel, ref SERVICE_DELAYED_AUTO_START_INFO info);

    [DllImport(AdvApi32, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool ChangeServiceConfig(IntPtr service, uint serviceType, uint startType, uint errorControl,
        string? binaryPathName, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? serviceStartName,
        string? password, string? displayName);

    [DllImport(AdvApi32, SetLastError = true)]
    public static extern bool StartService(IntPtr service, int numArgs, IntPtr[]? args);

    [DllImport(AdvApi32, SetLastError = true)]
    public static extern bool ControlService(IntPtr service, uint control, ref SERVICE_STATUS status);

    [DllImport(AdvApi32, SetLastError = true)]
    public static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, IntPtr buffer, uint bufferSize,
        out uint bytesNeeded);

    [DllImport(AdvApi32, SetLastError = true)]
    public static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport(AdvApi32, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool StartServiceCtrlDispatcher([In] SERVICE_TABLE_ENTRY[] serviceTable);

    [DllImport(AdvApi32, SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr RegisterServiceCtrlHandlerEx(string serviceName, HandlerExCallback handler,
        IntPtr context);

    [DllImport(AdvApi32, SetLastError = true)]
    public static extern bool SetServiceStatus(IntPtr statusHandle, ref SERVICE_STATUS status);

    public static int LastError => Marshal.GetLastWin32Error();
}
