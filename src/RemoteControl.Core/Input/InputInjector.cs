using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Win32;
using static RemoteControl.Core.Win32.Win32Types;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Input;

/// <summary>
/// Внедрение событий мыши и клавиатуры на сервере через SendInput.
/// Работает и на защищённом рабочем столе (UAC, экран входа), если агент запущен от SYSTEM:
/// поток на время ввода переключается на входной рабочий стол.
/// </summary>
public sealed class InputInjector
{
    private readonly List<INPUT> _buffer = new(64);
    private readonly object _gate = new();

    /// <summary>
    /// Поток внедрения: создаётся один раз и постоянно привязан к входному рабочему столу.
    /// На защищённом столе (UAC, экран входа) только так и работает SendInput.
    /// </summary>
    private readonly DesktopAttachedThread _thread = new("input-injection");

    /// <summary>Состояние Shift/Caps по пришедшим событиям: нужно для символов в сообщениях окна.</summary>
    private readonly ModifierState _modifiers = new();

    /// <summary>О блокировке ввода уже сказали — не повторяем на каждое движение.</summary>
    private bool _blockedReported;

    public long EventsInjected { get; private set; }
    public long EventsFailed { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>
    /// Каким путём доставлен последний пакет: «SendInput», «SendInput (полный доступ)»,
    /// «сообщения окна» или «нет». Пишется в журнал рядом с принятой клавишей.
    /// </summary>
    public string LastPath { get; private set; } = "нет";

    /// <summary>Инжектирует пакет записей. Координаты нормализованы относительно <paramref name="sourceRect"/>.</summary>
    public bool Inject(List<InputRecord> records, System.Drawing.Rectangle sourceRect, out string error)
    {
        error = string.Empty;
        if (records.Count == 0)
        {
            return true;
        }

        // Всё внедрение — на отдельном потоке, который держит привязку к входному рабочему столу.
        // Переключать рабочий стол на вызывающем потоке нельзя: он из пула, Windows отвечает
        // «занято» (170) либо поток остаётся на уже уничтоженном столе — так ввод и пропадал
        // в UAC и на экране входа.
        try
        {
            var (ok, reason) = _thread.Run(() =>
            {
                var sent = InjectOnThread(records, sourceRect, out var failure);
                return (sent, failure);
            }, TimeSpan.FromSeconds(3));
            error = reason;
            return ok;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            LastError = error;
            EventsFailed += records.Count;
            Log.Warn($"Ошибка внедрения ввода: {ex.Message}", nameof(InputInjector));
            return false;
        }
    }

    /// <summary>Внедрение на потоке, привязанном к нужному рабочему столу.</summary>
    private bool InjectOnThread(List<InputRecord> records, System.Drawing.Rectangle sourceRect, out string error)
    {
        error = string.Empty;

        // Состояние модификаторов ведём до отправки: по нему считается символ для WM_CHAR.
        foreach (var record in records)
        {
            _modifiers.Observe(record);
        }

        lock (_gate)
        {
            _buffer.Clear();
            foreach (var record in records)
            {
                Append(record, sourceRect);
            }

            if (_buffer.Count == 0)
            {
                return true;
            }

            var sent = User32.SendInput((uint)_buffer.Count, _buffer.ToArray(), Marshal.SizeOf<INPUT>());
            if (sent == 0)
            {
                var code = Marshal.GetLastWin32Error();

                // Отказано в доступе: на защищённом столе урезанных прав мало — переоткрываем
                // стол со всеми доступными и пробуем ещё раз.
                if (code == 5)
                {
                    var attachError = string.Empty;
                    var reattached = _thread.TryReattachWithFullAccess(out attachError);
                    if (reattached)
                    {
                        sent = User32.SendInput((uint)_buffer.Count, _buffer.ToArray(), Marshal.SizeOf<INPUT>());
                        if (sent > 0)
                        {
                            LastPath = "SendInput (полный доступ)";
                            Log.Info("Ввод на защищённом столе пошёл после переоткрытия стола со всеми правами",
                                nameof(InputInjector));
                        }
                    }
                    else
                    {
                        Log.Debug($"Переоткрыть стол со всеми правами не удалось: {attachError}",
                            nameof(InputInjector));
                    }
                }
            }

            if (sent == 0)
            {
                // SendInput на защищённом столе может быть запрещён полностью. Тогда доставляем
                // ввод сообщениями окну, которое на этом столе принимает ввод (экран входа, UAC).
                if (!string.Equals(_thread.DesktopName, DesktopAccess.DefaultDesktop, StringComparison.OrdinalIgnoreCase) &&
                    WindowMessageInput.TrySend(records, sourceRect, _modifiers, out var windowError))
                {
                    LastPath = "сообщения окна";
                    EventsInjected += records.Count;
                    LastError = null;
                    Log.Info($"Ввод на защищённом столе доставлен сообщениями окна " +
                             $"(рабочий стол «{_thread.DesktopName}»)", nameof(InputInjector));
                    return true;
                }

                var code = Marshal.GetLastWin32Error();
                LastPath = "нет";
                LastError = $"Ввод не доставлен ни SendInput (код {code}), ни сообщениями окна " +
                            $"(рабочий стол «{_thread.DesktopName}»)";
                EventsFailed += records.Count;
                error = LastError;
                Log.Warn(LastError, nameof(InputInjector));
                return false;
            }

            EventsInjected += sent;
            if (LastPath != "SendInput (полный доступ)")
            {
                LastPath = "SendInput";
            }

            // Проверка результата: SendInput может вернуть успех, а указатель при этом не
            // сдвинется — так ведёт себя заблокированное внедрение (чужой рабочий стол, UIPI).
            // Без этой проверки в журнале было бы «отправлено», хотя на экране ничего не менялось.
            VerifyPointer(records, sourceRect);
            if (sent < _buffer.Count)
            {
                LastError = $"SendInput отправил {sent} из {_buffer.Count} событий.";
            }
            else
            {
                LastError = null;
            }

            // Диагностика: по этому журналу видно, дошёл ли ввод до машины и что именно было
            // инжектировано (полезно, когда «мышь не реагирует»).
            Log.Debug($"Внедрено событий: {sent} ({DescribeRecords(records)}), " +
                      $"рабочий стол «{_thread.DesktopName}», область {sourceRect.Width}x{sourceRect.Height}",
                nameof(InputInjector));
            return true;
        }
    }

    /// <summary>Отправка Ctrl+Alt+Del и других SAS.</summary>
    public bool SendSecureAttention(out string error) => DesktopAccess.TrySendSecureAttention(out error);

    /// <summary>
    /// Сверяет положение указателя с тем, что просили: если SendInput «принял» перемещение, а
    /// указатель остался на месте, значит ввод заблокирован — и об этом надо сказать вслух.
    /// </summary>
    private void VerifyPointer(List<InputRecord> records, System.Drawing.Rectangle sourceRect)
    {
        var move = records.LastOrDefault(record => record.Kind == InputKind.MouseMove);
        if (move.Kind != InputKind.MouseMove || sourceRect.Width <= 0 || sourceRect.Height <= 0)
        {
            return;
        }

        var expectedX = sourceRect.X + (int)Math.Round(move.X / 65535.0 * sourceRect.Width);
        var expectedY = sourceRect.Y + (int)Math.Round(move.Y / 65535.0 * sourceRect.Height);
        if (!User32.GetCursorPos(out var actual))
        {
            return;
        }

        var dx = Math.Abs(actual.X - expectedX);
        var dy = Math.Abs(actual.Y - expectedY);

        // Допуск в несколько точек: округление нормализованных координат и масштаб экрана.
        if (dx <= 4 && dy <= 4)
        {
            _blockedReported = false;
            return;
        }

        if (_blockedReported)
        {
            return;
        }

        _blockedReported = true;
        LastError = $"SendInput принял перемещение, но указатель не сдвинулся: просили " +
                    $"{expectedX},{expectedY}, он на {actual.X},{actual.Y}; рабочий стол " +
                    $"«{_thread.DesktopName}».";
        Log.Warn(LastError, nameof(InputInjector));
    }

    /// <summary>Краткая сводка записей пакета — для журнала диагностики ввода.</summary>
    private static string DescribeRecords(List<InputRecord> records)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            var name = record.Kind switch
            {
                InputKind.MouseMove => "move",
                InputKind.MouseButton => "button",
                InputKind.MouseWheel or InputKind.MouseHWheel => "wheel",
                InputKind.KeyDown or InputKind.KeyUp => "key",
                _ => record.Kind.ToString(),
            };

            counts[name] = counts.TryGetValue(name, out var count) ? count + 1 : 1;
        }

        return string.Join(", ", counts.Select(pair => $"{pair.Key}:{pair.Value}"));
    }

    private void Append(in InputRecord record, System.Drawing.Rectangle sourceRect)
    {
        switch (record.Kind)
        {
            case InputKind.MouseMove:
                _buffer.Add(BuildMouseMove(record, sourceRect));
                break;

            case InputKind.MouseButton:
                _buffer.Add(BuildMouseButton(record));
                break;

            case InputKind.MouseWheel:
            case InputKind.MouseHWheel:
                _buffer.Add(BuildMouseWheel(record));
                break;

            case InputKind.KeyDown:
            case InputKind.KeyUp:
                if (record.TextChar != 0)
                {
                    AppendUnicode(record);
                }
                else
                {
                    _buffer.Add(BuildKey(record));
                }

                break;
        }
    }

    private static INPUT BuildMouseMove(in InputRecord record, System.Drawing.Rectangle sourceRect)
    {
        var virtualX = User32.GetSystemMetrics(SM_XVIRTUALSCREEN);
        var virtualY = User32.GetSystemMetrics(SM_YVIRTUALSCREEN);
        var virtualWidth = Math.Max(1, User32.GetSystemMetrics(SM_CXVIRTUALSCREEN));
        var virtualHeight = Math.Max(1, User32.GetSystemMetrics(SM_CYVIRTUALSCREEN));

        // Нормализованная координата → пиксели захваченной области → виртуальный рабочий стол.
        var pixelX = sourceRect.X + (int)Math.Round(record.X / 65535.0 * Math.Max(1, sourceRect.Width - 1));
        var pixelY = sourceRect.Y + (int)Math.Round(record.Y / 65535.0 * Math.Max(1, sourceRect.Height - 1));

        var absoluteX = (int)Math.Round((pixelX - virtualX) * 65535.0 / Math.Max(1, virtualWidth - 1));
        var absoluteY = (int)Math.Round((pixelY - virtualY) * 65535.0 / Math.Max(1, virtualHeight - 1));

        return new INPUT
        {
            type = INPUT_MOUSE,
            u = new INPUTUNION
            {
                mi = new MOUSEINPUT
                {
                    dx = Math.Clamp(absoluteX, 0, 65535),
                    dy = Math.Clamp(absoluteY, 0, 65535),
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                },
            },
        };
    }

    private static INPUT BuildMouseButton(in InputRecord record)
    {
        var down = record.IsButtonDown;
        uint flags;
        uint data = 0;
        switch ((int)record.Data1)
        {
            case 0:
                flags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
                break;
            case 1:
                flags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
                break;
            case 2:
                flags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
                break;
            case 3:
                flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                data = XBUTTON1;
                break;
            default:
                flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                data = XBUTTON2;
                break;
        }

        return new INPUT
        {
            type = INPUT_MOUSE,
            u = new INPUTUNION { mi = new MOUSEINPUT { mouseData = data, dwFlags = flags } },
        };
    }

    private static INPUT BuildMouseWheel(in InputRecord record)
    {
        var flags = record.Kind == InputKind.MouseHWheel ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL;
        return new INPUT
        {
            type = INPUT_MOUSE,
            u = new INPUTUNION
            {
                mi = new MOUSEINPUT
                {
                    mouseData = unchecked((uint)record.Data1),
                    dwFlags = flags,
                },
            },
        };
    }

    private static INPUT BuildKey(in InputRecord record)
    {
        var isUp = record.Kind == InputKind.KeyUp;
        var virtualKey = unchecked((ushort)record.Data1);
        var scanCode = record.ScanCode;
        var extended = (record.Flags & InputFlags.Extended) != 0;

        uint flags = 0;
        if (isUp)
        {
            flags |= KEYEVENTF_KEYUP;
        }

        if (extended)
        {
            flags |= KEYEVENTF_EXTENDEDKEY;
        }

        if (scanCode != 0)
        {
            // Скан-код работает независимо от раскладки и лучше подходит для комбинаций.
            flags |= KEYEVENTF_SCANCODE;
            return new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION { ki = new KEYBDINPUT { wScan = scanCode, dwFlags = flags } },
            };
        }

        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new INPUTUNION { ki = new KEYBDINPUT { wVk = virtualKey, dwFlags = flags } },
        };
    }

    private void AppendUnicode(in InputRecord record)
    {
        var code = record.TextChar;
        _buffer.Add(new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new INPUTUNION { ki = new KEYBDINPUT { wScan = code, dwFlags = KEYEVENTF_UNICODE } },
        });
        _buffer.Add(new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new INPUTUNION
            {
                ki = new KEYBDINPUT { wScan = code, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP },
            },
        });
    }

    /// <summary>Печать строки как последовательности Unicode-символов.</summary>
    public bool SendText(string text, out string error)
    {
        var records = new List<InputRecord>(text.Length);
        var stamp = Environment.TickCount;
        foreach (var ch in text)
        {
            records.Add(InputRecord.Text(ch, stamp));
        }

        return Inject(records, new System.Drawing.Rectangle(0, 0, 1, 1), out error);
    }
}

/// <summary>Сопоставление виртуальных клавиш, скан-кодов и расширенных клавиш.</summary>
public static class KeyMap
{
    /// <summary>Скан-код по виртуальной клавише (0 — неизвестно).</summary>
    public static ushort GetScanCode(int virtualKey)
    {
        if (virtualKey is 0x2A or 0x36)
        {
            return 0;
        }

        var scan = User32.MapVirtualKey((uint)virtualKey, User32.MAPVK_VK_TO_VSC_EX);
        if (scan == 0)
        {
            scan = User32.MapVirtualKey((uint)virtualKey, User32.MAPVK_VK_TO_VSC);
        }

        return (ushort)(scan & 0xFF);
    }

    private static readonly HashSet<int> ExtendedKeys =
    [
        0x21, // PageUp
        0x22, // PageDown
        0x23, // End
        0x24, // Home
        0x25, // Left
        0x26, // Up
        0x27, // Right
        0x28, // Down
        0x2D, // Insert
        0x2E, // Delete
        0x5B, // LWin
        0x5C, // RWin
        0x5D, // Apps
        0x6F, // Divide (numpad)
        0x90, // NumLock
        0x2C, // PrintScreen
        0xA3, // RightCtrl
        0xA5, // RightAlt
        0x0D, // Enter (numpad)
    ];

    public static bool IsExtended(int virtualKey) => ExtendedKeys.Contains(virtualKey);

    /// <summary>Клавиши-модификаторы, для которых нужен признак «системной» комбинации.</summary>
    public static bool IsSystemModifier(int virtualKey) =>
        virtualKey is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;

    /// <summary>Создать запись нажатия/отпускания клавиши.</summary>
    public static InputRecord CreateKey(int virtualKey, bool down, bool systemKey, int timestampMs)
    {
        var scanCode = GetScanCode(virtualKey);
        return InputRecord.Key(down ? InputKind.KeyDown : InputKind.KeyUp, (ushort)virtualKey, scanCode,
            IsExtended(virtualKey), systemKey, timestampMs);
    }

    public static string Describe(int virtualKey) => virtualKey switch
    {
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        0x1B => "Esc",
        0x20 => "Пробел",
        0x2C => "PrintScreen",
        0x2D => "Insert",
        0x2E => "Delete",
        0x10 or 0xA0 or 0xA1 => "Shift",
        0x11 or 0xA2 or 0xA3 => "Ctrl",
        0x12 or 0xA4 or 0xA5 => "Alt",
        0x5B or 0x5C => "Win",
        >= 0x70 and <= 0x87 => "F" + (virtualKey - 0x6F),
        >= 0x30 and <= 0x39 => ((char)virtualKey).ToString(),
        >= 0x41 and <= 0x5A => ((char)virtualKey).ToString(),
        _ => $"VK 0x{virtualKey:X2}",
    };
}
