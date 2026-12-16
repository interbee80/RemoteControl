using Microsoft.Win32;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Win32;

/// <summary>
/// Сочетание клавиш, которым в системе клиента переключается язык ввода.
/// </summary>
/// <remarks>
/// Windows хранит его в профиле пользователя: <c>HKCU\Keyboard Layout\Toggle</c>, значения
/// <c>Hotkey</c>, <c>Language Hotkey</c> и <c>Layout Hotkey</c>. Коды: 1 — Alt+Shift, 2 —
/// Ctrl+Shift, 3 — клавиша `ё`/`~`, 4 — не переключать. Если значений нет (обычное состояние
/// свежего профиля), действует умолчание Windows — **Alt+Shift**.
/// <para>
/// Дополнительно всегда поддерживаются Win+Space (штатное переключение раскладки) и Ctrl+Shift:
/// если человек привык к ним, запрещать их из-за отсутствия значения в реестре неправильно.
/// </para>
/// </remarks>
public static class LayoutHotkey
{
    private const string ToggleKey = @"Keyboard Layout\Toggle";

    /// <summary>Alt+Shift (значение по умолчанию).</summary>
    public const int AltShift = 1;

    /// <summary>Ctrl+Shift.</summary>
    public const int CtrlShift = 2;

    /// <summary>Клавиша слева от «1».</summary>
    public const int Grave = 3;

    /// <summary>Как настроено в системе: значение <c>Hotkey</c> или умолчание.</summary>
    public static int Mode
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(ToggleKey);
                if (key is null)
                {
                    return AltShift;
                }

                foreach (var name in new[] { "Hotkey", "Language Hotkey", "Layout Hotkey" })
                {
                    if (key.GetValue(name) is int value and >= 1 and <= 4)
                    {
                        return value;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"Сочетание переключения языка не прочитано: {ex.Message}", nameof(LayoutHotkey));
            }

            return AltShift;
        }
    }

    /// <summary>Человеческое описание настроенного сочетания — для журнала.</summary>
    public static string Describe(int mode) => mode switch
    {
        AltShift => "Alt+Shift",
        CtrlShift => "Ctrl+Shift",
        Grave => "клавиша «ё»/`~»",
        4 => "переключение отключено",
        _ => $"неизвестное значение {mode}",
    };

    /// <summary>
    /// Нажатие переключает язык? Проверяется момент, когда второй модификатор опускается вниз:
    /// так срабатывает и Alt+Shift, и Ctrl+Shift, независимо от порядка нажатия.
    /// </summary>
    public static bool IsToggle(int virtualKey, bool ctrl, bool alt, bool shift)
    {
        // Win+Space — штатное переключение раскладки, поддерживаем всегда.
        if (virtualKey == 0x20 && (User32.GetAsyncKeyState(0x5B) & 0x8000) != 0)
        {
            return true;
        }

        var modifier = IsModifierKey(virtualKey);
        if (!modifier)
        {
            return Mode == Grave && virtualKey is 0xC0 or 0xDF;
        }

        // Срабатывает в момент, когда опущен второй модификатор пары: первый уже зажат, второй
        // только что нажат. Порядок нажатия не важен — так работает и Alt+Shift, и Shift+Alt.
        return Mode switch
        {
            AltShift => IsShiftKey(virtualKey) && alt || IsAltKey(virtualKey) && shift,
            CtrlShift => IsShiftKey(virtualKey) && ctrl || IsControlKey(virtualKey) && shift,
            _ => false,
        };
    }

    private static bool IsModifierKey(int virtualKey)
        => IsShiftKey(virtualKey) || IsControlKey(virtualKey) || IsAltKey(virtualKey);

    private static bool IsShiftKey(int virtualKey) => virtualKey is 0x10 or 0xA0 or 0xA1;

    private static bool IsControlKey(int virtualKey) => virtualKey is 0x11 or 0xA2 or 0xA3;

    private static bool IsAltKey(int virtualKey) => virtualKey is 0x12 or 0xA4 or 0xA5;
}
