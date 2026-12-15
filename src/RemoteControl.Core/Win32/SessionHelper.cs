using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Win32;

/// <summary>Сеанс терминала Windows.</summary>
public sealed record SessionEntry(
    int SessionId,
    string StationName,
    Win32Types.WTS_CONNECTSTATE_CLASS State,
    string? UserName,
    string? Domain,
    bool IsRemote)
{
    public string DisplayName =>
        $"{SessionId}: {StationName} [{State}]{(string.IsNullOrEmpty(UserName) ? string.Empty : " " + Domain + "\\" + UserName)}";

    public bool HasUser => !string.IsNullOrEmpty(UserName);
}

/// <summary>
/// Работа с сеансами Windows. Служба работает в сеансе 0 и не видит рабочий стол
/// пользователя, поэтому захват и ввод выполняет отдельный процесс, запущенный внутрь
/// интерактивного сеанса от имени SYSTEM.
/// </summary>
public static class SessionHelper
{
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSLogoffSession(IntPtr hServer, int sessionId, bool wait);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSDisconnectSession(IntPtr hServer, int sessionId, bool wait);

    /// <summary>Номер сеанса, подключённого к физической консоли, или 0xFFFFFFFF, если его нет.</summary>
    public static int ActiveConsoleSessionId()
    {
        var id = AdvApi32.WTSGetActiveConsoleSessionId();
        return id == 0xFFFFFFFF ? -1 : (int)id;
    }

    public static IReadOnlyList<SessionEntry> EnumerateSessions()
    {
        var result = new List<SessionEntry>();
        if (!WtsApi32.WTSEnumerateSessions(0, 0, 1, out var buffer, out var count))
        {
            Log.Debug($"WTSEnumerateSessions не удалась: {Marshal.GetLastWin32Error()}", nameof(SessionHelper));
            return result;
        }

        try
        {
            var size = Marshal.SizeOf<Win32Types.WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<Win32Types.WTS_SESSION_INFO>(buffer + (i * size));
                var station = Marshal.PtrToStringUni(item.pWinStationName) ?? string.Empty;
                result.Add(new SessionEntry(
                    item.SessionID,
                    station,
                    item.State,
                    QueryString(item.SessionID, Win32Types.WTSUserName),
                    QueryString(item.SessionID, Win32Types.WTSDomainName),
                    QueryBool(item.SessionID, Win32Types.WTSIsRemoteSession)));
            }
        }
        finally
        {
            WtsApi32.WTSFreeMemory(buffer);
        }

        return result;
    }

    /// <summary>Сеанс, к которому нужно подключиться: активная консоль, иначе любой активный.</summary>
    public static SessionEntry? FindTargetSession()
    {
        var sessions = EnumerateSessions();
        var console = ActiveConsoleSessionId();
        var entry = sessions.FirstOrDefault(s => s.SessionId == console && s.SessionId != 0);
        if (entry is not null)
        {
            return entry;
        }

        return sessions.FirstOrDefault(s =>
            s.SessionId != 0 &&
            (s.State == Win32Types.WTS_CONNECTSTATE_CLASS.WTSActive ||
             s.State == Win32Types.WTS_CONNECTSTATE_CLASS.WTSConnected));
    }

    public static string? QueryString(int sessionId, int infoClass)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!WtsApi32.WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out buffer, out _))
            {
                return null;
            }

            return Marshal.PtrToStringUni(buffer);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                WtsApi32.WTSFreeMemory(buffer);
            }
        }
    }

    private static bool QueryBool(int sessionId, int infoClass)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!WtsApi32.WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out buffer, out var length) ||
                length < 1)
            {
                return false;
            }

            return Marshal.ReadByte(buffer) != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                WtsApi32.WTSFreeMemory(buffer);
            }
        }
    }

    public static bool Logoff(int sessionId)
    {
        var ok = WTSLogoffSession(IntPtr.Zero, sessionId, false);
        if (!ok)
        {
            Log.Warn($"WTSLogoffSession({sessionId}) не удалась: {Marshal.GetLastWin32Error()}", nameof(SessionHelper));
        }

        return ok;
    }

    public static bool Disconnect(int sessionId)
        => WTSDisconnectSession(IntPtr.Zero, sessionId, false);

    /// <summary>
    /// Запуск процесса внутри интерактивного сеанса.
    /// Сначала пробуем SYSTEM-токен (нужен для защищённого рабочего стола),
    /// затем — токен вошедшего пользователя.
    /// </summary>
    public static bool TryLaunchInSession(string executable, string arguments, int sessionId, bool preferSystemToken,
        out int processId, out string error)
    {
        processId = 0;
        error = string.Empty;

        if (preferSystemToken)
        {
            if (TryLaunchWithSystemToken(executable, arguments, sessionId, out processId, out var systemError))
            {
                return true;
            }

            error = systemError;
            Log.Warn($"Не удалось запустить процесс от SYSTEM в сеансе {sessionId}: {systemError}. " +
                     "Пробуем от имени пользователя.", nameof(SessionHelper));
        }

        if (TryLaunchWithUserToken(executable, arguments, sessionId, out processId, out var userError))
        {
            return true;
        }

        // Последняя попытка — запуск своим токеном. Нужна в портативном режиме (--console
        // вошедшим пользователем): сервер уже в нужном интерактивном сеансе, но ни
        // SetTokenInformation, ни WTSQueryUserToken без SeTcbPrivilege недоступны.
        // Дублировать собственный токен не требуется — у него уже тот же сеанс.
        if (TryLaunchWithCurrentToken(executable, arguments, sessionId, out processId, out var selfError))
        {
            Log.Info($"Процесс запущен токеном текущего процесса (сеанс {sessionId}): " +
                     "захват защищённого рабочего стола (UAC, экран входа) недоступен.", nameof(SessionHelper));
            return true;
        }

        error = string.IsNullOrEmpty(error) ? userError : $"{error}; {userError}";
        if (!string.IsNullOrEmpty(selfError))
        {
            error = $"{error}; {selfError}";
        }

        return false;
    }

    /// <summary>
    /// Запуск процесса своим токеном, без дублирования и привилегий: работает только когда
    /// текущий процесс уже находится в нужном интерактивном сеансе.
    /// </summary>
    private static bool TryLaunchWithCurrentToken(string executable, string arguments, int sessionId,
        out int processId, out string error)
    {
        processId = 0;
        error = string.Empty;

        var currentSession = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        if (currentSession != sessionId)
        {
            error = $"текущий процесс в сеансе {currentSession}, требуется {sessionId}";
            return false;
        }

        var startup = new Win32Types.STARTUPINFO
        {
            cb = Marshal.SizeOf<Win32Types.STARTUPINFO>(),
            lpDesktop = @"winsta0\default",
        };

        var commandLine = $"\"{executable}\" {arguments}";
        if (!AdvApi32.CreateProcessW(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                Win32Types.CREATE_UNICODE_ENVIRONMENT | Win32Types.CREATE_NO_WINDOW, IntPtr.Zero,
                Path.GetDirectoryName(executable), ref startup, out var info))
        {
            error = $"CreateProcess: {Marshal.GetLastWin32Error()}";
            return false;
        }

        processId = info.dwProcessId;
        AdvApi32.CloseHandle(info.hProcess);
        AdvApi32.CloseHandle(info.hThread);
        return true;
    }

    private static bool TryLaunchWithSystemToken(string executable, string arguments, int sessionId, out int processId,
        out string error)
    {
        processId = 0;
        error = string.Empty;

        PrivilegeHelper.TryEnable("SeTcbPrivilege", out var tcbError);
        PrivilegeHelper.TryEnable("SeAssignPrimaryTokenPrivilege", out _);
        PrivilegeHelper.TryEnable("SeIncreaseQuotaPrivilege", out _);

        if (!string.IsNullOrEmpty(tcbError))
        {
            Log.Debug($"SeTcbPrivilege: {tcbError}", nameof(SessionHelper));
        }

        if (!AdvApi32.OpenProcessToken(AdvApi32.GetCurrentProcess(), Win32Types.TOKEN_ALL_ACCESS, out var token))
        {
            error = $"OpenProcessToken: {Marshal.GetLastWin32Error()}";
            return false;
        }

        try
        {
            if (!AdvApi32.DuplicateTokenEx(token, Win32Types.MAXIMUM_ALLOWED, IntPtr.Zero,
                    Win32Types.SecurityImpersonation, Win32Types.TokenPrimary, out var duplicated))
            {
                error = $"DuplicateTokenEx: {Marshal.GetLastWin32Error()}";
                return false;
            }

            try
            {
                var sid = sessionId;
                if (!AdvApi32.SetTokenInformation(duplicated, Win32Types.TokenSessionId, ref sid, sizeof(int)))
                {
                    error = $"SetTokenInformation(TokenSessionId={sessionId}): {Marshal.GetLastWin32Error()}";
                    return false;
                }

                return CreateProcessWithToken(duplicated, executable, arguments,
                    Path.GetDirectoryName(executable), out processId, out error);
            }
            finally
            {
                AdvApi32.CloseHandle(duplicated);
            }
        }
        finally
        {
            AdvApi32.CloseHandle(token);
        }
    }

    private static bool TryLaunchWithUserToken(string executable, string arguments, int sessionId, out int processId,
        out string error)
    {
        processId = 0;
        error = string.Empty;

        if (!WtsApi32.WTSQueryUserToken(sessionId, out var userToken))
        {
            error = $"WTSQueryUserToken({sessionId}): {Marshal.GetLastWin32Error()} (в сеансе нет пользователя?)";
            return false;
        }

        try
        {
            if (!AdvApi32.DuplicateTokenEx(userToken, Win32Types.MAXIMUM_ALLOWED, IntPtr.Zero,
                    Win32Types.SecurityImpersonation, Win32Types.TokenPrimary, out var duplicated))
            {
                error = $"DuplicateTokenEx(user): {Marshal.GetLastWin32Error()}";
                return false;
            }

            try
            {
                return CreateProcessWithToken(duplicated, executable, arguments,
                    Path.GetDirectoryName(executable), out processId, out error);
            }
            finally
            {
                AdvApi32.CloseHandle(duplicated);
            }
        }
        finally
        {
            AdvApi32.CloseHandle(userToken);
        }
    }

    private static bool CreateProcessWithToken(IntPtr token, string executable, string arguments, string? workDir,
        out int processId, out string error)
    {
        processId = 0;
        error = string.Empty;

        PrivilegeHelper.TryEnable("SeIncreaseQuotaPrivilege", out _);

        var startup = new Win32Types.STARTUPINFO
        {
            cb = Marshal.SizeOf<Win32Types.STARTUPINFO>(),
            lpDesktop = @"winsta0\default",
        };

        var commandLine = $"\"{executable}\" {arguments}";
        var created = AdvApi32.CreateProcessAsUser(token, executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
            Win32Types.CREATE_UNICODE_ENVIRONMENT | Win32Types.CREATE_NO_WINDOW, IntPtr.Zero, workDir, ref startup,
            out var info);

        if (!created)
        {
            error = $"CreateProcessAsUser: {Marshal.GetLastWin32Error()}";
            return false;
        }

        processId = info.dwProcessId;
        AdvApi32.CloseHandle(info.hProcess);
        AdvApi32.CloseHandle(info.hThread);
        return true;
    }

    public static string GetCurrentProcessUser()
    {
        try
        {
            return System.Security.Principal.WindowsIdentity.GetCurrent().Name;
        }
        catch
        {
            return "?";
        }
    }

    public static bool IsSystem =>
        string.Equals(GetCurrentProcessUser(), "NT AUTHORITY\\SYSTEM", StringComparison.OrdinalIgnoreCase);

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                return new System.Security.Principal.WindowsPrincipal(identity)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }
}

/// <summary>Включение привилегий текущего процесса (SeTcbPrivilege, SeShutdownPrivilege и т. п.).</summary>
public static class PrivilegeHelper
{
    private const int ErrorNotAllAssigned = 1300;

    public static bool TryEnable(string privilegeName, out string error)
    {
        error = string.Empty;
        if (!AdvApi32.OpenProcessToken(AdvApi32.GetCurrentProcess(),
                Win32Types.TOKEN_ADJUST_PRIVILEGES | Win32Types.TOKEN_QUERY, out var token))
        {
            error = $"OpenProcessToken: {Marshal.GetLastWin32Error()}";
            return false;
        }

        try
        {
            if (!AdvApi32.LookupPrivilegeValue(null, privilegeName, out var luid))
            {
                error = $"LookupPrivilegeValue({privilegeName}): {Marshal.GetLastWin32Error()}";
                return false;
            }

            var privileges = new Win32Types.TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privileges = new Win32Types.LUID_AND_ATTRIBUTES
                {
                    Luid = luid,
                    Attributes = Win32Types.SE_PRIVILEGE_ENABLED,
                },
            };

            if (!AdvApi32.AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero))
            {
                error = $"AdjustTokenPrivileges({privilegeName}): {Marshal.GetLastWin32Error()}";
                return false;
            }

            var last = Marshal.GetLastWin32Error();
            if (last == ErrorNotAllAssigned)
            {
                error = $"привилегия {privilegeName} не назначена процессу";
                return false;
            }

            return true;
        }
        finally
        {
            AdvApi32.CloseHandle(token);
        }
    }

    public static bool HasPrivilegeEnabled(string privilegeName)
    {
        if (!AdvApi32.OpenProcessToken(AdvApi32.GetCurrentProcess(), Win32Types.TOKEN_QUERY, out var token))
        {
            return false;
        }

        AdvApi32.CloseHandle(token);
        return TryEnable(privilegeName, out _);
    }
}
