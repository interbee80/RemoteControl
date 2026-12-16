using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Win32;
#pragma warning disable CS0618 // протокол v1 (legacy): записи ввода пока описаны типами v1

namespace RemoteControl.Core.Input;

/// <summary>
/// Доставка ввода окну защищённого рабочего стола сообщениями — когда <c>SendInput</c> запрещён.
/// </summary>
/// <remarks>
/// На защищённом рабочем столе (`Winlogon`: экран входа, UAC) <c>SendInput</c> отказывает с кодом
/// 5, даже когда поток к этому столу привязан и работает от SYSTEM. Тогда остаётся отправить
/// сообщения напрямую окну, которое на этом столе принимает ввод: <c>WM_MOUSEMOVE</c>,
/// <c>WM_LBUTTONDOWN</c>/<c>WM_LBUTTONUP</c>, <c>WM_MOUSEWHEEL</c>, <c>WM_KEYDOWN</c>/<c>WM_KEYUP</c>.
/// <para>
/// Это заведомо менее надёжно, чем настоящее внедрение: сообщения не проходят через очередь ввода,
/// поэтому окно может ждать реальных состояний клавиатуры. Но для окна входа и запроса UAC это
/// единственный путь без отдельной библиотеки внутри `LogonUI`.
/// </para>
/// </remarks>
public static class WindowMessageInput
{
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;

    private const int MK_LBUTTON = 0x0001;
    private const int MK_RBUTTON = 0x0002;
    private const int MK_MBUTTON = 0x0010;

    /// <summary>
    /// Отправляет пакет сообщений окну, принимающему ввод на текущем рабочем столе потока.
    /// Возвращает <c>false</c>, если окно не найдено или сообщения не приняты.
    /// </summary>
    public static bool TrySend(IReadOnlyList<InputRecord> records, System.Drawing.Rectangle sourceRect,
        ModifierState modifiers, out string error)
    {
        ArgumentNullException.ThrowIfNull(records);
        error = string.Empty;
        if (records.Count == 0)
        {
            return true;
        }

        var mouseWindow = User32.GetForegroundWindow();
        if (mouseWindow == IntPtr.Zero)
        {
            error = "на защищённом рабочем столе нет активного окна (GetForegroundWindow вернула 0)";
            return false;
        }

        var keyboardWindow = FindFocusWindow(mouseWindow);

        // Раскладка берётся у потока окна-получателя: у экрана входа и запроса UAC она своя,
        // и символ для WM_CHAR должен совпасть именно с ней.
        var keyboardThread = User32.GetWindowThreadProcessId(keyboardWindow, out _);
        var layout = keyboardThread != 0 ? User32.GetKeyboardLayout(keyboardThread) : IntPtr.Zero;

        var sent = 0;
        foreach (var record in records)
        {
            if (!TrySendOne(record, sourceRect, mouseWindow, keyboardWindow, modifiers, layout))
            {
                error = $"окно «{Describe(mouseWindow)}» не приняло запись {record.Kind}";
                return false;
            }

            sent++;
        }

        Log.Debug($"Ввод сообщениями окна: {sent} записей, окно «{Describe(mouseWindow)}», " +
                  $"фокус «{Describe(keyboardWindow)}»", nameof(WindowMessageInput));
        return true;
    }

    private static bool TrySendOne(InputRecord record, System.Drawing.Rectangle sourceRect,
        IntPtr mouseWindow, IntPtr keyboardWindow, ModifierState modifiers, IntPtr layout)
    {
        switch (record.Kind)
        {
            case InputKind.MouseMove:
            {
                var point = ToClient(mouseWindow, record.X, record.Y, sourceRect);
                return User32.PostMessage(mouseWindow, WM_MOUSEMOVE, IntPtr.Zero, MakeLParam(point));
            }

            case InputKind.MouseButton:
            {
                var point = ToClient(mouseWindow, record.X, record.Y, sourceRect);
                var (down, up, flag) = ButtonMessages(record);
                if (!down.HasValue)
                {
                    return false;
                }

                var message = record.IsButtonDown ? down.Value : up!.Value;
                var wParam = new IntPtr(record.IsButtonDown ? flag : 0);
                return User32.PostMessage(mouseWindow, message, wParam, MakeLParam(point));
            }

            case InputKind.MouseWheel or InputKind.MouseHWheel:
            {
                var point = ToClient(mouseWindow, record.X, record.Y, sourceRect);
                var delta = (int)record.Data1 << 16;
                return User32.PostMessage(mouseWindow, WM_MOUSEWHEEL, new IntPtr(delta), MakeLParam(point));
            }

            case InputKind.KeyDown:
            {
                // Модификаторы окну не нужны: символ приходит готовым в WM_CHAR. Если ещё и
                // сообщить «Shift нажат», поле применит сдвиг повторно — заглавная превратится
                // в строчную. Отсюда и было «правый Shift работает непредсказуемо».
                if (IsModifier(record))
                {
                    return true;
                }

                // Один источник символа на одну клавишу. Если клавиша даёт символ, отправляем
                // ТОЛЬКО WM_CHAR с нашим символом: окно, получив ещё и WM_KEYDOWN, переводит
                // его в символ по своему состоянию клавиатуры, и текст задваивается (или
                // получается разным при одинаковых нажатиях — «Shift работает непредсказуемо»).
                // Символ от клиента точнее: он посчитан в его раскладке с учётом реального
                // состояния Shift/Caps. Свой расчёт — запасной путь, если клиент старый.
                var character = record.TextChar > 0
                    ? record.TextChar
                    : modifiers.ToChar((ushort)record.Data1, record.ScanCode, layout);

                // Диагностика: видно, что именно ушло по клавише и с каким состоянием
                // модификаторов. По этой строке понятно, почему не работает Shift.
                Log.Debug($"Сообщения окна: vk=0x{(ushort)record.Data1:X2} scan=0x{record.ScanCode:X2} " +
                          $"shift={(modifiers.Shift ? "да" : "нет")} caps={(modifiers.CapsLock ? "да" : "нет")} " +
                          $"→ {(character > 0 ? $"«{(char)character}»" : "без символа")}, " +
                          $"окно «{Describe(keyboardWindow)}»", nameof(WindowMessageInput));

                if (character > 0)
                {
                    return User32.PostMessage(keyboardWindow, WM_CHAR, new IntPtr(character),
                        MakeKeyLParam(record));
                }

                // Символа нет — это навигация (Tab, Enter, стрелки, Delete, F-клавиши): её окно
                // понимает только по сообщению клавиши, wParam — виртуальный код.
                var message = (record.Flags & InputFlags.SystemKey) != 0 ? WM_SYSKEYDOWN : WM_KEYDOWN;
                return User32.PostMessage(keyboardWindow, message, new IntPtr(record.Data1),
                    MakeKeyLParam(record));
            }

            case InputKind.KeyUp:
            {
                if (IsModifier(record))
                {
                    return true;
                }

                // Отпускание символьной клавиши окну не нужно: символ уже доставлен WM_CHAR,
                // а «нажатое состояние» окно берёт из своего учёта, а не из сообщений.
                if (record.TextChar > 0 ||
                    modifiers.ToChar((ushort)record.Data1, record.ScanCode, layout) > 0)
                {
                    return true;
                }

                var message = (record.Flags & InputFlags.SystemKey) != 0 ? WM_SYSKEYUP : WM_KEYUP;
                return User32.PostMessage(keyboardWindow, message, new IntPtr(record.Data1), MakeKeyLParam(record));
            }

            default:
                return false;
        }
    }

    /// <summary>Клавиша-модификатор (Shift, Ctrl, Alt, Win, Caps Lock): в окно её не отправляем.</summary>
    private static bool IsModifier(in InputRecord record)
    {
        var virtualKey = (int)record.Data1;
        return virtualKey is 0x10 or 0x11 or 0x12 or 0x14 or 0x5B or 0x5C;
    }

    /// <summary>Окно, которое на этом рабочем столе держит фокус ввода; иначе — активное окно.</summary>
    private static IntPtr FindFocusWindow(IntPtr fallback)
    {
        var thread = User32.GetWindowThreadProcessId(fallback, out _);
        if (thread == 0)
        {
            return fallback;
        }

        var info = new User32.GUITHREADINFO { cbSize = Marshal.SizeOf<User32.GUITHREADINFO>() };
        if (!User32.GetGUIThreadInfo(thread, ref info))
        {
            return fallback;
        }

        if (info.hwndFocus != IntPtr.Zero)
        {
            return info.hwndFocus;
        }

        return info.hwndActive != IntPtr.Zero ? info.hwndActive : fallback;
    }

    private static (uint? Down, uint? Up, int Flag) ButtonMessages(InputRecord record)
    {
        var button = record.Data1;
        return button switch
        {
            1 => (WM_LBUTTONDOWN, WM_LBUTTONUP, MK_LBUTTON),
            2 => (WM_RBUTTONDOWN, WM_RBUTTONUP, MK_RBUTTON),
            3 => (WM_MBUTTONDOWN, WM_MBUTTONUP, MK_MBUTTON),
            _ => ((uint?)null, null, 0),
        };
    }

    /// <summary>Доли 0…65535 → координаты клиентской области окна.</summary>
    private static Win32Types.POINT ToClient(IntPtr window, ushort x, ushort y, System.Drawing.Rectangle sourceRect)
    {
        var point = new Win32Types.POINT
        {
            X = sourceRect.X + (int)Math.Round(x / 65535.0 * Math.Max(1, sourceRect.Width)),
            Y = sourceRect.Y + (int)Math.Round(y / 65535.0 * Math.Max(1, sourceRect.Height)),
        };

        User32.ScreenToClient(window, ref point);
        return point;
    }

    private static IntPtr MakeLParam(Win32Types.POINT point)
        => new((point.Y << 16) | (point.X & 0xFFFF));

    private static IntPtr MakeKeyLParam(InputRecord record)
    {
        var scan = record.ScanCode & 0xFF;
        var extended = (record.Flags & InputFlags.Extended) != 0 ? 1 : 0;
        var previous = record.Kind == InputKind.KeyUp ? 1 : 0;
        var value = (previous << 30) | (extended << 24) | (scan << 16) | 1;
        return new IntPtr(value);
    }

    private static string Describe(IntPtr window)
    {
        if (window == IntPtr.Zero)
        {
            return "нет окна";
        }

        var name = new System.Text.StringBuilder(256);
        User32.GetClassName(window, name, name.Capacity);
        var cls = name.Length > 0 ? name.ToString() : "?";
        User32.GetWindowThreadProcessId(window, out var processId);
        return $"0x{window.ToInt64():X} класса «{cls}», процесс {processId}";
    }
}
