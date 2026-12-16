using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Win32;
using static RemoteControl.Core.Win32.Win32Types;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Input;

/// <summary>
/// Низкоуровневые хуки клавиатуры и мыши на стороне клиента.
/// Нужны для перехвата системных комбинаций (Alt+Tab, Win, Ctrl+Esc), которые
/// обычные события WPF не получают. Хук ставится на потоке с циклом сообщений
/// (в WPF-клиенте — поток UI).
/// </summary>
public sealed class LowLevelInputHook : IDisposable
{
    private User32.LowLevelKeyboardProc? _keyboardProc;
    private User32.LowLevelMouseProc? _mouseProc;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;
    private volatile bool _suppress;

    /// <summary>Клавиатурное событие: (виртуальная клавиша, скан-код, нажатие, расширенная).</summary>
    public event Action<int, int, bool, bool>? KeyboardEvent;

    /// <summary>Событие мыши в экранных координатах клиента: (x, y, кнопка (-1 при движении), нажатие).</summary>
    public event Action<int, int, int, bool>? MouseEvent;

    /// <summary>Колесо мыши: (delta, горизонтальное).</summary>
    public event Action<int, bool>? MouseWheel;

    /// <summary>Подавлять события локально (клиент не должен реагировать на свои же нажатия).</summary>
    public bool SuppressLocal
    {
        get => _suppress;
        set => _suppress = value;
    }

    /// <summary>
    /// Уточнение подавления: вызывается для каждой клавиши, <c>true</c> — не пропускать
    /// клавишу локально. Если фильтр не задан, действует <see cref="SuppressLocal"/> целиком.
    /// Ошибка внутри фильтра трактуется как «не подавлять»: клавиатура важнее перехвата.
    /// </summary>
    public Func<int, bool>? SuppressKeyFilter { get; set; }

    public bool IsKeyboardHooked => _keyboardHook != IntPtr.Zero;
    public bool IsMouseHooked => _mouseHook != IntPtr.Zero;

    public bool Install(bool keyboard = true, bool mouse = true)
    {
        var module = AdvApi32.GetModuleHandle(null);
        if (keyboard && _keyboardHook == IntPtr.Zero)
        {
            _keyboardProc = KeyboardCallback;
            _keyboardHook = User32.SetWindowsHookEx(User32.WH_KEYBOARD_LL, _keyboardProc, module, 0);
            if (_keyboardHook == IntPtr.Zero)
            {
                Log.Warn($"Не удалось установить хук клавиатуры: {Marshal.GetLastWin32Error()}", nameof(LowLevelInputHook));
            }
        }

        if (mouse && _mouseHook == IntPtr.Zero)
        {
            _mouseProc = MouseCallback;
            _mouseHook = User32.SetWindowsHookEx(User32.WH_MOUSE_LL, _mouseProc, module, 0);
            if (_mouseHook == IntPtr.Zero)
            {
                Log.Warn($"Не удалось установить хук мыши: {Marshal.GetLastWin32Error()}", nameof(LowLevelInputHook));
            }
        }

        return _keyboardHook != IntPtr.Zero || _mouseHook != IntPtr.Zero;
    }

    private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var info = Marshal.PtrToStructure<User32.KBDLLHOOKSTRUCT>(lParam);
                var injected = (info.flags & User32.LLKHF_INJECTED) != 0;
                var isDown = (info.flags & User32.LLKHF_UP) == 0;
                var message = (int)wParam;
                // WM_KEYDOWN=0x100, WM_KEYUP=0x101, WM_SYSKEYDOWN=0x104, WM_SYSKEYUP=0x105

                if (!injected)
                {
                    // Четвёртый аргумент — признак РАСШИРЕННОЙ клавиши, а не системной:
                    // именно так он описан в контракте события и так его ждут обработчики.
                    // Раньше сюда попадал isSystem, из-за чего левый Alt уходил как правый
                    // (расширенный), а вместе с ним ломалось и Alt+Tab.
                    var extended = (info.flags & User32.LLKHF_EXTENDED) != 0;
                    KeyboardEvent?.Invoke((int)info.vkCode, (int)info.scanCode,
                        isDown || message is not (0x101 or 0x105), extended);
                    if (WouldSuppress((int)info.vkCode))
                    {
                        return 1;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"Хук клавиатуры: {ex.Message}", nameof(LowLevelInputHook));
            }
        }

        return User32.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    /// <summary>
    /// Будет ли клавиша подавлена локально. Открыт для проверки в самотесте: главное
    /// свойство — при ошибке фильтра клавиша НЕ подавляется, иначе сломанный фильтр
    /// отбирает у пользователя клавиатуру.
    /// </summary>
    public bool WouldSuppress(int virtualKey)
    {
        if (!_suppress)
        {
            return false;
        }

        var filter = SuppressKeyFilter;
        if (filter is null)
        {
            return true;
        }

        try
        {
            return filter(virtualKey);
        }
        catch (Exception ex)
        {
            Log.Debug($"Фильтр подавления клавиш: {ex.Message}", nameof(LowLevelInputHook));
            return false;
        }
    }

    private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var info = Marshal.PtrToStructure<User32.MSLLHOOKSTRUCT>(lParam);
                if ((info.flags & User32.LLMHF_INJECTED) == 0)
                {
                    var message = (int)wParam;
                    var x = info.pt.X;
                    var y = info.pt.Y;
                    switch (message)
                    {
                        case 0x0200: // WM_MOUSEMOVE
                            MouseEvent?.Invoke(x, y, -1, false);
                            break;
                        case 0x0201:
                            MouseEvent?.Invoke(x, y, 0, true);
                            break;
                        case 0x0202:
                            MouseEvent?.Invoke(x, y, 0, false);
                            break;
                        case 0x0204:
                            MouseEvent?.Invoke(x, y, 1, true);
                            break;
                        case 0x0205:
                            MouseEvent?.Invoke(x, y, 1, false);
                            break;
                        case 0x0207:
                            MouseEvent?.Invoke(x, y, 2, true);
                            break;
                        case 0x0208:
                            MouseEvent?.Invoke(x, y, 2, false);
                            break;
                        case 0x020B: // XBUTTON down
                        case 0x020C: // XBUTTON up
                            var button = (int)((info.mouseData >> 16) & 0xFFFF);
                            MouseEvent?.Invoke(x, y, button == 1 ? 3 : 4, message == 0x020B);
                            break;
                        case 0x020A: // WM_MOUSEWHEEL
                            MouseWheel?.Invoke((short)((info.mouseData >> 16) & 0xFFFF), false);
                            break;
                        case 0x020E: // WM_MOUSEHWHEEL
                            MouseWheel?.Invoke((short)((info.mouseData >> 16) & 0xFFFF), true);
                            break;
                    }

                    if (SuppressLocal && message != 0x0200)
                    {
                        return 1;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"Хук мыши: {ex.Message}", nameof(LowLevelInputHook));
            }
        }

        return User32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    public void Uninstall()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            User32.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }

        if (_mouseHook != IntPtr.Zero)
        {
            User32.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        _keyboardProc = null;
        _mouseProc = null;
    }

    public void Dispose() => Uninstall();
}

/// <summary>Накопитель записей ввода для отправки пакетами.</summary>
public sealed class InputBatcher
{
    private readonly List<InputRecord> _records = new(64);
    private readonly object _gate = new();

    /// <summary>Максимальный размер пакета, чтобы не задерживать отзывчивость.</summary>
    public int MaxBatchSize { get; set; } = 32;

    public void Add(InputRecord record)
    {
        lock (_gate)
        {
            _records.Add(record);
        }
    }

    /// <summary>Забрать текущий пакет (пустой список, если записей нет).</summary>
    public List<InputRecord> Take()
    {
        lock (_gate)
        {
            if (_records.Count == 0)
            {
                return [];
            }

            var result = new List<InputRecord>(_records);
            _records.Clear();
            return result;
        }
    }

    public bool HasPending
    {
        get
        {
            lock (_gate)
            {
                return _records.Count > 0;
            }
        }
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _records.Count;
            }
        }
    }
}
