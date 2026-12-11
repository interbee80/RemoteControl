using System.Runtime.InteropServices;
using System.Security.Principal;

namespace RemoteControl.Core.Security;

/// <summary>
/// Вход по учётной записи Windows самого сервера: проверяем логин и пароль через
/// <c>LogonUser</c> (сетевой вход, без создания интерактивного сеанса) и требуем
/// членства в группе «Администраторы».
/// </summary>
public static class WindowsAccountAuth
{
    private const string Advapi = "advapi32.dll";
    private const string Kernel = "kernel32.dll";

    private const int Logon32LogonNetwork = 3;
    private const int Logon32ProviderDefault = 0;

    [DllImport(Advapi, SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool LogonUserW(string user, string? domain, string password, int logonType,
        int logonProvider, out IntPtr token);

    [DllImport(Advapi, SetLastError = true)]
    private static extern bool CheckTokenMembership(IntPtr token, byte[] sidToCheck,
        [MarshalAs(UnmanagedType.Bool)] out bool isMember);

    [DllImport(Kernel, SetLastError = true, ExactSpelling = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Проверить учётную запись. Домен можно указать как «ПК\пользователь» или «домен\пользователь»;
    /// без домена считается локальная учётная запись сервера.
    /// </summary>
    public static bool TryAuthenticateAdmin(string userName, string password, out string displayName, out string error)
    {
        displayName = string.Empty;
        error = string.Empty;

        var (user, domain) = SplitUserName(userName);
        if (user.Length == 0 || string.IsNullOrEmpty(password))
        {
            error = "Не указан логин или пароль учётной записи.";
            return false;
        }

        if (!LogonUserW(user, domain, password, Logon32LogonNetwork, Logon32ProviderDefault, out var token))
        {
            var code = Marshal.GetLastWin32Error();
            error = code switch
            {
                1326 => "Неверный логин или пароль учётной записи.",
                1331 => "Учётная запись отключена.",
                1907 => "Требуется смена пароля учётной записи.",
                _ => $"Не удалось проверить учётную запись (код {code}).",
            };
            return false;
        }

        try
        {
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var sid = new byte[admins.BinaryLength];
            admins.GetBinaryForm(sid, 0);

            if (!CheckTokenMembership(token, sid, out var isMember) || !isMember)
            {
                error = "Учётная запись не входит в группу «Администраторы».";
                return false;
            }

            displayName = domain.Length == 0 || domain == "."
                ? user
                : $"{domain}\\{user}";
            return true;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private static (string User, string Domain) SplitUserName(string userName)
    {
        var trimmed = (userName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return (string.Empty, ".");
        }

        var slash = trimmed.IndexOf('\\');
        if (slash > 0 && slash < trimmed.Length - 1)
        {
            return (trimmed[(slash + 1)..], trimmed[..slash]);
        }

        // «user@domain» оставляем целиком: LogonUser принимает формат UPN в поле пользователя.
        return trimmed.Contains('@') ? (trimmed, string.Empty) : (trimmed, ".");
    }
}
