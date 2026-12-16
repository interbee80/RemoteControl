using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Input;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Client.Services;

/// <summary>
/// Перехват клавиатуры для активного сеанса: пока захват включён, все клавиши уходят на
/// сервер и не обрабатываются локально.
/// </summary>
/// <remarks>
/// Работает низкоуровневым хуком: обычные события окна системные сочетания (Alt+Tab, Win) не
/// получают — их забирает Windows раньше. Хук снимается при потере захвата, поэтому локальные
/// поля ввода окна работают как обычно.
/// <para>
/// Комбинация выхода (<c>Ctrl+Alt+Shift+Q</c>) не перехватывается и локально не подавляется:
/// иначе пользователь запирается в чужой клавиатуре. При выходе всё, что осталось нажатым,
/// отпускается на сервере.
/// </para>
/// </remarks>
public sealed class KeyboardCapture : IDisposable
{
    private readonly LowLevelInputHook _hook = new();
    private readonly Dictionary<ushort, (ushort ScanCode, bool Extended, bool System)> _pressed = [];

    private bool _enabled;
    private bool _ctrl;
    private bool _alt;
    private bool _shift;

    /// <summary>
    /// Caps Lock включён. Ведём сами: GetKeyState/GetAsyncKeyState при подавленных клавишах
    /// отвечают неверно, а наш поток событий хука — упорядочен и полон.
    /// </summary>
    private bool _capsLock;

    /// <summary>Защищённое внимание уже отправлено для текущего удержания Ctrl+Alt+End.</summary>
    private bool _secureAttentionSent;

    /// <summary>Клавиша отправлена на сервер: (виртуальный код, скан-код, действие, extended, system).</summary>
    public event Action<KeyCommand>? KeySent;

    /// <summary>Захват включён или выключен.</summary>
    public event Action<bool>? StateChanged;

    /// <summary>Захват не удалось включить: причина для строки состояния.</summary>
    public event Action<string>? Failed;

    /// <summary>Запрошено защищённое внимание (Ctrl+Alt+End — аналог Ctrl+Alt+Del).</summary>
    public event Action? SecureAttentionRequested;

    /// <summary>Запрошен выход из захвата (Ctrl+Alt+Shift+Q).</summary>
    public event Action? ExitRequested;

    /// <summary>
    /// Нажата комбинация смены языка. Перехват подавляет её локально, поэтому раскладку клиента
    /// переключаем сами: иначе Alt+Shift не работает и символы считаются в прежней раскладке.
    /// </summary>
    public event Action? LayoutToggleRequested;

    /// <summary>Виртуальные коды: Ctrl, Alt, Shift, Q.</summary>
    private const int VirtualControl = 0x11;
    private const int VirtualMenu = 0x12;
    private const int VirtualShift = 0x10;
    private const int VirtualQ = 0x51;
    private const int VirtualEnd = 0x23;
    private const int VirtualCapsLock = 0x14;

    /// <summary>Захват включён.</summary>
    public bool IsEnabled => _enabled;

    /// <summary>Включает захват: хук встаёт, локальные нажатия подавляются.</summary>
    public void Enable()
    {
        if (_enabled)
        {
            return;
        }

        _hook.KeyboardEvent += OnKeyboardEvent;
        _hook.SuppressLocal = true;
        _hook.SuppressKeyFilter = ShouldSuppress;

        if (!_hook.Install(keyboard: true, mouse: false))
        {
            _hook.KeyboardEvent -= OnKeyboardEvent;
            var reason = "хук клавиатуры не установлен (нужны права или другой рабочий стол)";
            Log.Warn($"Захват клавиатуры не включён: {reason}", nameof(KeyboardCapture));
            Failed?.Invoke(reason);
            return;
        }

        _enabled = true;
        StateChanged?.Invoke(true);
        Log.Info("Захват клавиатуры включён: выход — Ctrl+Alt+Shift+Q.", nameof(KeyboardCapture));
    }

    /// <summary>Выключает захват и отпускает всё, что осталось нажатым на сервере.</summary>
    public void Disable()
    {
        if (!_enabled)
        {
            return;
        }

        _enabled = false;
        _hook.KeyboardEvent -= OnKeyboardEvent;
        _hook.Uninstall();
        ReleasePressed();
        StateChanged?.Invoke(false);
        Log.Info("Захват клавиатуры выключен.", nameof(KeyboardCapture));
    }

    /// <summary>
    /// Отпускает на сервере всё, что мы нажали. Вызывается при выключении захвата, смене
    /// вкладки и закрытии сеанса: иначе клавиша, зажатая в момент ухода, осталась бы нажатой.
    /// </summary>
    public void ReleasePressed()
    {
        if (_pressed.Count == 0)
        {
            return;
        }

        foreach (var (virtualKey, info) in _pressed.ToList())
        {
            // Отпускаем тем же скан-кодом и флагами, какими нажимали: иначе система отпустит
            // не ту клавишу (правый Ctrl вместо левого) и нажатие останется.
            KeySent?.Invoke(new KeyCommand(virtualKey, info.ScanCode, KeyAction.Up,
                info.Extended, info.System));
        }

        _pressed.Clear();
        _ctrl = false;
        _alt = false;
        _shift = false;
        _capsLock = false;
        _secureAttentionSent = false;
    }

    private bool ShouldSuppress(int virtualKey)
    {
        // Комбинацию выхода пропускаем локально: она не уходит на сервер и не подавляется.
        if (IsExitCombination(virtualKey))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Ctrl+Alt+Shift+Q. Проверяется по текущему состоянию модификаторов, поэтому порядок
    /// нажатия не важен: главное, что все три зажаты в момент Q.
    /// </summary>
    private bool IsExitCombination(int virtualKey)
        => _ctrl && _alt && _shift && virtualKey is VirtualQ or 0x51;

    private void OnKeyboardEvent(int virtualKey, int scanCode, bool down, bool extended)
    {
        TrackModifiers(virtualKey, down);

        // Ctrl+Alt+Del перехватить нельзя: сочетание обрабатывает ядро Windows. Как и в RDP,
        // его роль играет Ctrl+Alt+End — сервер отправит защищённое внимание сам.
        if (_ctrl && _alt && virtualKey == VirtualEnd && down)
        {
            // Автоповтор удерживаемой клавиши не должен превращаться в поток Ctrl+Alt+Del:
            // на сервере это дорогая операция, а в журнале — лавина одинаковых строк.
            if (!_secureAttentionSent)
            {
                _secureAttentionSent = true;
                SecureAttentionRequested?.Invoke();
            }

            return;
        }

        if (virtualKey == VirtualEnd && !down)
        {
            _secureAttentionSent = false;
        }

        // Смена языка: переключаем раскладку клиента и НЕ отправляем комбинацию на сервер —
        // иначе переключились бы обе стороны и смысл потерялся.
        if (down && Core.Win32.LayoutHotkey.IsToggle(virtualKey, _ctrl, _alt, _shift))
        {
            Log.Info($"Смена языка ({Core.Win32.LayoutHotkey.Describe(Core.Win32.LayoutHotkey.Mode)}) — " +
                     "переключаю раскладку клиента", nameof(KeyboardCapture));
            LayoutToggleRequested?.Invoke();
            return;
        }

        if (IsExitCombination(virtualKey) && down)
        {
            // Клавиши-модификаторы к этому моменту уже ушли на сервер как Down; Disable()
            // отпустит их, поэтому здесь ничего не отправляем и Q на сервер не пускаем.
            ExitRequested?.Invoke();
            return;
        }

        // Модификаторы отправляем обобщённым кодом: SendInput не принимает VK_LSHIFT/VK_RSHIFT
        // (0xA0/0xA1) как виртуальный код, а сторона клавиши различается скан-кодом (0x2A/0x36).
        // Раньше правый Shift уходил как 0xA1 и не срабатывал нигде — ни на рабочем столе, ни
        // на защищённом.
        var key = (ushort)(virtualKey switch
        {
            0xA0 or 0xA1 => VirtualShift,
            0xA2 or 0xA3 => VirtualControl,
            0xA4 or 0xA5 => VirtualMenu,
            _ => virtualKey,
        });
        // Расширенность: что сказал хук, плюс наша таблица (для клавиш, которые зависят от неё
        // жёстко: правые модификаторы, стрелки, навигация, Win, NumpadEnter).
        var info = ((ushort)scanCode, extended || IsExtended(virtualKey), IsSystem(virtualKey));

        if (down)
        {
            _pressed[key] = info;
        }
        else
        {
            _pressed.Remove(key);
        }

        // Символ считаем на клиенте: раскладка и состояние Shift/Caps известны именно здесь.
        // Сервер использует его для доставки ввода на защищённый рабочий стол, где своего
        // состояния клавиатуры нет, и заглавные не зависят от того, дошло ли событие Shift.
        var text = down ? ToCharacter(key, info.Item1) : (ushort)0;

        // Диагностика отправки: по ней видно, уходит ли правая клавиша-модификатор, с каким
        // скан-кодом и какой символ посчитан. Без этого «не работает правый Shift» — угадывание.
        // Полный лог отправки: все клавиши, включая системные, с скан-кодом и символом, который
        // уйдёт на сервер. Уровень «информация» — чтобы строки были видны без особых ключей
        // запуска; клавиш человек нажимает немного, журнал не забивается.
        Log.Info($"ОТПРАВКА ключ: vk=0x{key:X2} scan=0x{info.Item1:X2}" +
                 $"{(info.Item2 ? " extended" : string.Empty)}" +
                 $"{(info.Item3 ? " system" : string.Empty)}" +
                 $"{(down ? " Down" : " Up")}" +
                 $"{(text > 0 ? $" символ «{(char)text}»" : string.Empty)}" +
                 $" shift={(_shift ? "хук" : IsPressed(0x10, 0xA0, 0xA1) ? "опрос" : "нет")}" +
                 $" caps={(_capsLock ? "хук" : (Core.Win32.User32.GetKeyState(0x14) & 0x0001) != 0 ? "опрос" : "нет")}",
            nameof(KeyboardCapture));

        KeySent?.Invoke(new KeyCommand(key, info.Item1,
            down ? KeyAction.Down : KeyAction.Up, info.Item2, info.Item3, text));
    }

    /// <summary>Нажата ли любая из клавиш (по опросу системы — второй источник состояния).</summary>
    private static bool IsPressed(params int[] virtualKeys)
        => virtualKeys.Any(virtualKey => (Core.Win32.User32.GetAsyncKeyState(virtualKey) & 0x8000) != 0);

    /// <summary>
    /// Символ, который даёт клавиша при текущем состоянии клавиатуры клиента. Ноль, если клавиша
    /// символа не даёт (навигация, модификатор, F-клавиши).
    /// </summary>
    private ushort ToCharacter(ushort virtualKey, ushort scanCode)
    {
        try
        {
            // Состояние берём из СВОЕГО учёта модификаторов (см. TrackModifiers). Ни
            // GetKeyboardState, ни GetAsyncKeyState здесь не годятся: перехват подавляет нажатия
            // локально, очередь потока их не видит, и состояние отвечало «Shift отпущен» даже
            // когда он был зажат — из-за этого любые буквы уходили строчными.
            var state = new byte[256];
            if (_shift || IsPressed(0x10, 0xA0, 0xA1))
            {
                state[0x10] = 0x80;
            }

            if (_ctrl || IsPressed(0x11, 0xA2, 0xA3))
            {
                state[0x11] = 0x80;
            }

            if (_alt || IsPressed(0x12, 0xA4, 0xA5))
            {
                state[0x12] = 0x80;
            }

            if (_capsLock || (Core.Win32.User32.GetKeyState(0x14) & 0x0001) != 0)
            {
                state[0x14] = 0x01;
            }

            var buffer = new char[4];
            var layout = Core.Win32.User32.GetKeyboardLayout(0);
            var count = Core.Win32.User32.ToUnicodeEx(virtualKey, scanCode, state, buffer, buffer.Length, 0,
                layout);
            if (count != 1 || buffer[0] < ' ')
            {
                return 0;
            }

            // Отправляем символ как есть: ровно то, что пользователь набрал на своей клавиатуре
            // (с учётом его раскладки, Shift и Caps). Никаких преобразований регистра — ни здесь,
            // ни на сервере.
            return buffer[0];
        }
        catch (Exception ex)
        {
            Log.Debug($"Символ клавиши не вычислен: {ex.Message}", nameof(KeyboardCapture));
            return 0;
        }
    }

    /// <summary>Запоминает состояние модификаторов — по ним распознаётся комбинация выхода.</summary>
    private void TrackModifiers(int virtualKey, bool down)
    {
        // Хук отдаёт и общий код (VK_CONTROL), и конкретный (VK_LCONTROL/VK_RCONTROL) — в
        // зависимости от того, какая клавиша нажата и что знает система. Учитываем оба вида,
        // иначе комбинация выхода не распознаётся.
        var left = virtualKey switch
        {
            0x11 or 0xA2 or 0xA3 => VirtualControl,
            0x12 or 0xA4 or 0xA5 => VirtualMenu,
            0x10 or 0xA0 or 0xA1 => VirtualShift,
            _ => 0,
        };

        var key = left != 0 ? left : virtualKey;
        switch (key)
        {
            case VirtualControl:
                _ctrl = down;
                break;
            case VirtualMenu:
                _alt = down;
                break;
            case VirtualShift:
                _shift = down;
                break;
            case VirtualCapsLock when down:
                _capsLock = !_capsLock;
                break;
        }
    }

    /// <summary>Клавиша расширенная: правые модификаторы, стрелки, навигация, Win, NumpadEnter.</summary>
    private static bool IsExtended(int virtualKey) => virtualKey switch
    {
        0xA3 or 0xA5 => true,                       // правые Ctrl и Alt
        0x25 or 0x26 or 0x27 or 0x28 => true,       // стрелки
        0x21 or 0x22 or 0x23 or 0x24 or 0x2D or 0x2E => true, // PgUp/PgDn/End/Home/Insert/Delete
        0x5B or 0x5C or 0x5D => true,               // Win, Win, Apps
        0x0D or 0x6F => true,                       // NumpadEnter и NumpadDivide
        _ => false,
    };

    /// <summary>Системная клавиша: Alt и Win формируют WM_SYSKEYDOWN.</summary>
    private static bool IsSystem(int virtualKey)
        => virtualKey is 0x12 or 0xA4 or 0xA5 or 0x5B or 0x5C;

    public void Dispose()
    {
        Disable();
        _hook.Dispose();
    }
}
