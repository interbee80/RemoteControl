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

    /// <summary>Клавиша отправлена на сервер: (виртуальный код, скан-код, действие, extended, system).</summary>
    public event Action<KeyCommand>? KeySent;

    /// <summary>Захват включён или выключен.</summary>
    public event Action<bool>? StateChanged;

    /// <summary>Захват не удалось включить: причина для строки состояния.</summary>
    public event Action<string>? Failed;

    /// <summary>Запрошен выход из захвата (Ctrl+Alt+Shift+Q).</summary>
    public event Action? ExitRequested;

    /// <summary>Виртуальные коды: Ctrl, Alt, Shift, Q.</summary>
    private const int VirtualControl = 0x11;
    private const int VirtualMenu = 0x12;
    private const int VirtualShift = 0x10;
    private const int VirtualQ = 0x51;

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

    private bool IsExitCombination(int virtualKey)
        => _ctrl && _alt && _shift && virtualKey == VirtualQ;

    private void OnKeyboardEvent(int virtualKey, int scanCode, bool down, bool extended)
    {
        TrackModifiers(virtualKey, down);

        if (IsExitCombination(virtualKey) && down)
        {
            ExitRequested?.Invoke();
            return;
        }

        var key = (ushort)virtualKey;
        var info = ((ushort)scanCode, extended || IsExtended(virtualKey), IsSystem(virtualKey));

        if (down)
        {
            _pressed[key] = info;
        }
        else
        {
            _pressed.Remove(key);
        }

        KeySent?.Invoke(new KeyCommand(key, info.Item1,
            down ? KeyAction.Down : KeyAction.Up, info.Item2, info.Item3));
    }

    /// <summary>Запоминает состояние модификаторов — по ним распознаётся комбинация выхода.</summary>
    private void TrackModifiers(int virtualKey, bool down)
    {
        var left = virtualKey switch
        {
            0xA2 or 0xA3 => VirtualControl,
            0xA4 or 0xA5 => VirtualMenu,
            0xA0 or 0xA1 => VirtualShift,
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
