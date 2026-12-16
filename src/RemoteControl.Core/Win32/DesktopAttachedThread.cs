using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Win32;

/// <summary>
/// Отдельный поток, постоянно привязанный к текущему входному рабочему столу.
/// </summary>
/// <remarks>
/// Зачем это нужно. <c>SetThreadDesktop</c> нельзя делать на произвольном потоке: Windows
/// отказывает (код 170, «занято»), если поток уже создал окна или хуки, а потоки из пула такой
/// гарантии не дают. Хуже того, после смены рабочего стола (UAC, экран входа, выход пользователя)
/// поток, привязанный к прежнему столу, остаётся на уже уничтоженном столе: переключиться с него
/// нельзя, и всё, что он делает (захват экрана, внедрение ввода), попадает в пустоту. Именно
/// поэтому картинка замирала при выходе пользователя, а ввод не работал ни в UAC, ни на экране
/// входа.
/// <para>
/// Этот поток создаётся один раз, окон и хуков не создаёт, привязку не снимает и переключается
/// на новый стол при каждой смене — сколько угодно раз. Дескриптор стола остаётся открытым, пока
/// стол не сменится: закрывать его, пока поток к нему привязан, нельзя.
/// </para>
/// </remarks>
public sealed class DesktopAttachedThread : IDisposable
{
    private readonly object _attachGate = new();
    private readonly object _runGate = new();
    private readonly ManualResetEventSlim _signal = new(false);
    private readonly Thread _thread;

    private Action? _pending;
    private IntPtr _desktop;
    private string _desktopName = DesktopAccess.DefaultDesktop;
    private bool _warnedAttachFailure;
    private volatile bool _disposed;

    /// <summary>
    /// Переключаться ли на защищённый рабочий стол. Выключено — поток остаётся на рабочем столе
    /// пользователя, даже когда активен UAC или экран входа (настройка сервера secureDesktop).
    /// </summary>
    private readonly bool _allowSecureDesktop;

    /// <param name="name">Имя потока — видно в отладчике и журнале.</param>
    /// <param name="allowSecureDesktop">Разрешено ли переключаться на защищённый рабочий стол.</param>
    public DesktopAttachedThread(string name, bool allowSecureDesktop = true)
    {
        _allowSecureDesktop = allowSecureDesktop;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = name,
        };

        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>Рабочий стол, к которому привязан поток прямо сейчас.</summary>
    public string DesktopName
    {
        get
        {
            lock (_attachGate)
            {
                return _desktopName;
            }
        }
    }

    /// <summary>Сколько раз поток переключался на другой рабочий стол.</summary>
    public int Switches { get; private set; }

    /// <summary>Причина последнего отказа привязки (для журнала и самотеста).</summary>
    public string? LastAttachError { get; private set; }

    /// <summary>
    /// Выполняет действие на привязанном потоке, предварительно переключив его на входной рабочий
    /// стол. Исключение действия пробрасывается вызывающему.
    /// </summary>
    public void Run(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Exception? failure = null;
        Run(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            return true;
        });

        if (failure is not null)
        {
            throw failure;
        }
    }

    /// <summary>Выполняет функцию на привязанном потоке и возвращает её результат.</summary>
    public T Run<T>(Func<T> work) => Run(work, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// То же с ограничением ожидания: если поток занят дольше (например, завис на привязке к
    /// рабочему столу), вызывающий не блокируется навсегда — иначе встал бы поток приёма команд,
    /// а по сторожу простоя закрылся бы весь сеанс.
    /// </summary>
    public T Run<T>(Func<T> work, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(DesktopAttachedThread));
        }

        // Вызовы сериализуются: у нас один поток, и очередь ему не нужна.
        lock (_runGate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(DesktopAttachedThread));
            }

            T result = default!;
            Exception? failure = null;
            using var done = new ManualResetEventSlim(false);
            _pending = () =>
            {
                try
                {
                    AttachToInputDesktop();
                    result = work();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    done.Set();
                }
            };

            _signal.Set();
            var timeoutMs = timeout == Timeout.InfiniteTimeSpan ? Timeout.Infinite : (int)timeout.TotalMilliseconds;
            if (!done.Wait(timeoutMs) && timeoutMs != Timeout.Infinite)
            {
                LastAttachError = $"поток занят дольше {timeout.TotalSeconds:F0} с (привязка к рабочему столу)";
                throw new TimeoutException(LastAttachError);
            }

            if (failure is not null)
            {
                throw failure;
            }

            return result;
        }
    }

    private void Run()
    {
        while (!_disposed)
        {
            _signal.Wait();
            if (_disposed)
            {
                return;
            }

            _signal.Reset();
            var work = Interlocked.Exchange(ref _pending, null);
            work?.Invoke();
        }
    }

    /// <summary>
    /// Переоткрывает входной рабочий стол «со всеми правами, какие дадут» и привязывается заново.
    /// Нужно, когда внедрение отказано по доступу: урезанный набор прав на защищённом столе
    /// недостаточен, а <c>MAXIMUM_ALLOWED</c> отдаёт то, что система готова дать SYSTEM-процессу.
    /// </summary>
    public bool TryReattachWithFullAccess(out string error)
    {
        error = string.Empty;
        var input = DesktopAccess.QueryInputDesktop();
        if (!input.Opened)
        {
            error = "входной рабочий стол не открылся";
            return false;
        }

        var opened = User32.OpenInputDesktop(0, false, DesktopAccess.MaximumAllowed);
        if (opened == IntPtr.Zero)
        {
            error = $"OpenInputDesktop(MAXIMUM_ALLOWED) на «{input.Name}»: {Marshal.GetLastWin32Error()}";
            return false;
        }

        lock (_attachGate)
        {
            if (!User32.SetThreadDesktop(opened))
            {
                error = $"SetThreadDesktop({input.Name}): {Marshal.GetLastWin32Error()}";
                User32.CloseDesktop(opened);
                return false;
            }

            if (_desktop != IntPtr.Zero)
            {
                User32.CloseDesktop(_desktop);
            }

            _desktop = opened;
            _desktopName = input.Name;
            LastAttachError = null;
            Switches++;
        }

        Log.Info($"Рабочий стол «{input.Name}»: поток переоткрыт со всеми доступными правами",
            nameof(DesktopAttachedThread));
        return true;
    }

    /// <summary>Привязывает поток к текущему входному рабочему столу, если он отличается.</summary>
    private void AttachToInputDesktop()
    {
        var input = DesktopAccess.QueryInputDesktop();
        if (!_allowSecureDesktop && input.IsSecure)
        {
            // Защищённый стол показывать запрещено: остаёмся на рабочем столе пользователя.
            LastAttachError = $"рабочий стол «{input.Name}» защищённый, а показ запрещён настройкой";
            return;
        }

        if (!input.Opened)
        {
            // Входной стол прочитать не удалось (бывает в момент смены стола, когда прежний уже
            // не активен). Это не повод работать на мёртвом столе: пробуем вернуться на обычный —
            // иначе и захват, и ввод продолжают биться в «отказано в доступе» (код 5).
            LastAttachError = "входной рабочий стол не открылся";
            var fallback = User32.OpenDesktop(DesktopAccess.DefaultDesktop, 0, false,
                DesktopAccess.DesktopRights);
            if (fallback == IntPtr.Zero)
            {
                WarnOnce($"Входной рабочий стол не открылся, и обычный тоже " +
                         $"({Marshal.GetLastWin32Error()}) — остаёмся на «{DesktopAccess.GetThreadDesktopName()}».");
                return;
            }

            Attach(fallback, DesktopAccess.DefaultDesktop, isSecure: false, isDefault: true);
            return;
        }

        lock (_attachGate)
        {
            if (string.Equals(input.Name, _desktopName, StringComparison.OrdinalIgnoreCase) &&
                (_desktop != IntPtr.Zero || input.IsDefault))
            {
                return;
            }

            var opened = User32.OpenInputDesktop(0, false, DesktopAccess.DesktopRights);
            if (opened == IntPtr.Zero)
            {
                // Второй заход — по имени: оно уже известно из запроса.
                var code = Marshal.GetLastWin32Error();
                opened = User32.OpenDesktop(input.Name, 0, false, DesktopAccess.DesktopRights);
                LastAttachError = opened == IntPtr.Zero
                    ? $"OpenInputDesktop({input.Name}): {code}, OpenDesktop: {Marshal.GetLastWin32Error()}"
                    : null;
            }

            if (opened == IntPtr.Zero)
            {
                WarnOnce($"Не удалось открыть рабочий стол «{input.Name}»: {LastAttachError}");
                return;
            }

            Attach(opened, input.Name, input.IsSecure, input.IsDefault);
        }
    }

    /// <summary>Привязывает поток к открытому рабочему столу и запоминает его.</summary>
    private void Attach(IntPtr opened, string name, bool isSecure, bool isDefault)
    {
        if (!User32.SetThreadDesktop(opened))
        {
            var code = Marshal.GetLastWin32Error();
            LastAttachError = $"SetThreadDesktop({name}): {code}";
            User32.CloseDesktop(opened);
            WarnOnce($"Не удалось привязать поток к столу «{name}» (код {code}), " +
                     $"поток остаётся на «{DesktopAccess.GetThreadDesktopName()}».");
            return;
        }

        if (_desktop != IntPtr.Zero)
        {
            // Прежний стол закрываем только после успешной привязки к новому.
            User32.CloseDesktop(_desktop);
        }

        _desktop = opened;
        _desktopName = name;
        Switches++;
        LastAttachError = null;
        _warnedAttachFailure = false;

        if (!isDefault)
        {
            // Видно при обычном уровне журнала: работа ушла на защищённый рабочий стол.
            Log.Info($"Рабочий стол «{name}»{(isSecure ? " (защищённый)" : string.Empty)}: " +
                     "поток переключён", nameof(DesktopAttachedThread));
        }
    }

    private void WarnOnce(string message)
    {
        if (_warnedAttachFailure)
        {
            return;
        }

        _warnedAttachFailure = true;
        Log.Warn($"{message} (поток: «{DesktopAccess.GetThreadDesktopName()}»)", nameof(DesktopAttachedThread));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _signal.Set();

        lock (_attachGate)
        {
            if (_desktop != IntPtr.Zero)
            {
                User32.CloseDesktop(_desktop);
                _desktop = IntPtr.Zero;
            }
        }
    }
}
