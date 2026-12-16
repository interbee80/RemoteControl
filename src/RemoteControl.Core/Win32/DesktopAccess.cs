using System.Runtime.InteropServices;
using System.Text;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Win32;

/// <summary>
/// Доступ к рабочим столам. Именно этот механизм обеспечивает работу со «скрытыми» окнами:
/// экран входа в систему (LogonUI), запрос UAC и другие защищённые рабочие столы
/// становятся доступны, если поток агента переключить на входной рабочий стол.
/// Агент должен работать в интерактивном сеансе от имени SYSTEM.
/// </summary>
public static class DesktopAccess
{
    /// <summary>Имя рабочего стола по умолчанию.</summary>
    public const string DefaultDesktop = "Default";

    /// <summary>Рабочий стол входа в систему и UAC.</summary>
    public const string SecureDesktop = "Winlogon";

    /// <summary>Снимок входного рабочего стола.</summary>
    public readonly record struct InputDesktopInfo(string Name, bool IsSecure, bool Opened)
    {
        public bool IsDefault => string.Equals(Name, DefaultDesktop, StringComparison.OrdinalIgnoreCase);

        public override string ToString() => $"{Name}{(IsSecure ? " (защищённый)" : string.Empty)}";
    }

    /// <summary>Права, с которыми открывается рабочий стол: чтение, запись, создание окон, переключение.</summary>
    /// <summary>
    /// «Все права, какие дадут»: для защищённого стола набор прав важен — с урезанным набором
    /// SendInput на нём отвечает «отказано в доступе» (код 5).
    /// </summary>
    internal const uint MaximumAllowed = 0x02000000;

    internal const uint DesktopRights =
        Win32Types.DESKTOP_READOBJECTS | Win32Types.DESKTOP_WRITEOBJECTS |
        Win32Types.DESKTOP_CREATEWINDOW | Win32Types.DESKTOP_SWITCHDESKTOP;

    /// <summary>Имя входного (активного) рабочего стола — того, который видит пользователь.</summary>
    public static InputDesktopInfo QueryInputDesktop()
    {
        var handle = User32.OpenInputDesktop(0, false, DesktopRights);
        if (handle == IntPtr.Zero)
        {
            return new InputDesktopInfo(DefaultDesktop, false, false);
        }

        try
        {
            var name = GetDesktopName(handle) ?? "?";
            return new InputDesktopInfo(name, IsSecureName(name), true);
        }
        finally
        {
            User32.CloseDesktop(handle);
        }
    }

    public static string GetThreadDesktopName()
    {
        var handle = User32.GetThreadDesktop(User32.GetCurrentThreadId());
        return handle == IntPtr.Zero ? "?" : GetDesktopName(handle) ?? "?";
    }

    public static bool IsSecureDesktopActive()
    {
        var info = QueryInputDesktop();
        return info.Opened && info.IsSecure;
    }

    public static bool IsSecureName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        // Winlogon — вход в систему и UAC; Screen-saver — экран блокировки; «Secure Desktop» —
        // как называется стол UAC на части систем. Всё это не рабочий стол пользователя, и
        // показывать его клиенту можно только осознанно.
        return name.StartsWith(SecureDesktop, StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Screen-saver", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Logon", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Secure", StringComparison.OrdinalIgnoreCase);
    }

    public static string? GetDesktopName(IntPtr desktopHandle)
    {
        var buffer = new StringBuilder(260);
        if (User32.GetUserObjectInformation(desktopHandle, Win32Types.UOI_NAME, buffer, buffer.Capacity * 2, out _))
        {
            return buffer.ToString();
        }

        return null;
    }

    /// <summary>
    /// Переключение потока на нужный рабочий стол на время операции.
    /// Обязательно освобождать (using) — поток возвращается на исходный рабочий стол.
    /// Поток не должен иметь собственных окон и хуков.
    /// </summary>
    public sealed class Scope : IDisposable
    {
        private readonly IntPtr _originalDesktop;
        private readonly IntPtr _openedDesktop;
        private readonly bool _switched;

        private Scope(IntPtr original, IntPtr opened, string name, bool switched)
        {
            _originalDesktop = original;
            _openedDesktop = opened;
            _switched = switched;
            Name = name;
        }

        /// <summary>Имя рабочего стола, к которому привязан поток.</summary>
        public string Name { get; }

        public bool IsSecure => IsSecureName(Name);

        /// <summary>Вошли ли в чужой рабочий стол (если false — операция идёт на текущем).</summary>
        public bool Switched => _switched;

        /// <summary>
        /// Открыть входной рабочий стол и привязать к нему текущий поток.
        /// Возвращает null, если открыть не удалось (нет прав, рабочий стол недоступен).
        /// </summary>
        public static Scope? EnterInputDesktop()
        {
            var opened = User32.OpenInputDesktop(0, false, DesktopRights);
            if (opened == IntPtr.Zero)
            {
                return null;
            }

            var name = GetDesktopName(opened) ?? "?";
            var original = User32.GetThreadDesktop(User32.GetCurrentThreadId());
            if (User32.SetThreadDesktop(opened))
            {
                return new Scope(original, opened, name, true);
            }

            var error = Marshal.GetLastWin32Error();
            Log.Debug($"SetThreadDesktop({name}) не удалась: {error} (поток уже привязан к «{GetThreadDesktopName()}»)");
            User32.CloseDesktop(opened);

            // Работаем на текущем рабочем столе потока.
            return new Scope(original, IntPtr.Zero, GetThreadDesktopName(), false);
        }

        /// <summary>Привязать поток к рабочему столу по имени (например, winsta0\Winlogon).</summary>
        public static Scope? Enter(string desktopName)
        {
            var opened = User32.OpenDesktop(desktopName, 0, false, DesktopRights);
            if (opened == IntPtr.Zero)
            {
                Log.Debug($"OpenDesktop({desktopName}): {Marshal.GetLastWin32Error()}");
                return null;
            }

            var original = User32.GetThreadDesktop(User32.GetCurrentThreadId());
            if (User32.SetThreadDesktop(opened))
            {
                return new Scope(original, opened, desktopName, true);
            }

            Log.Debug($"SetThreadDesktop({desktopName}): {Marshal.GetLastWin32Error()}");
            User32.CloseDesktop(opened);
            return null;
        }

        public void Dispose()
        {
            if (_switched && _originalDesktop != IntPtr.Zero)
            {
                if (!User32.SetThreadDesktop(_originalDesktop))
                {
                    Log.Debug($"Не удалось вернуть поток на исходный рабочий стол: {Marshal.GetLastWin32Error()}");
                }
            }

            if (_openedDesktop != IntPtr.Zero)
            {
                User32.CloseDesktop(_openedDesktop);
            }
        }
    }

    /// <summary>
    /// Программный Ctrl+Alt+Del. SendInput не может сгенерировать SAS —
    /// Windows разрешает только SendSAS, и только процессу, работающему как SYSTEM.
    /// </summary>
    public static bool TrySendSecureAttention(out string error)
    {
        error = string.Empty;
        try
        {
            // Политика: при нулевом SoftwareSASGeneration вызов молча ничего не делает, и снаружи
            // это выглядит как «отправлено, но экрана безопасности нет». Проверяем заранее.
            var policy = Core.Security.SasPolicy.Read();
            if (policy == 0)
            {
                error = Core.Security.SasPolicy.Explain(0);
                Log.Warn($"SendSAS не выполнен: {error}", nameof(DesktopRights));
                return false;
            }

            SasApi.SendSAS(false);
            Log.Info($"SendSAS: запрос Ctrl+Alt+Del отправлен ({Core.Security.SasPolicy.Explain(policy)})",
                nameof(DesktopRights));
            return true;
        }
        catch (DllNotFoundException)
        {
            error = "Библиотека sas.dll недоступна в этой версии Windows.";
        }
        catch (Exception ex)
        {
            error = $"SendSAS: {ex.Message}. Требуется запуск агента от имени SYSTEM.";
        }

        Log.Warn(error, nameof(DesktopRights));
        return false;
    }
}
