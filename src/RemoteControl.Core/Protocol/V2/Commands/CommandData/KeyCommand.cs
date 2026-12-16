using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Нажатие или отпускание любой клавиши.
/// </summary>
/// <remarks>
/// Передаются и виртуальный код, и скан-код: по скану клавишу находят игры и диалоги (он не
/// зависит от раскладки), по виртуальному коду — раскладка. Флаг <c>Extended</c> обязателен:
/// без него правый Ctrl не отличается от левого, правый Alt — от левого, NumpadEnter — от
/// обычного Enter. Флаг <c>System</c> нужен Alt и Win, иначе система не сформирует
/// <c>WM_SYSKEYDOWN</c> и сочетания вроде Alt+Tab не сработают.
/// <para>
/// Автоповтор не передаётся: команда нажимает клавишу и оставляет её нажатой, повтор делает
/// операционная система. Ctrl+Alt+Del этой командой не выражается — для неё отдельная
/// команда <see cref="SecureAttentionCommand"/>.
/// </para>
/// </remarks>
public sealed class KeyCommand : BaseCommandData
{
    public KeyCommand()
    {
    }

    public KeyCommand(ushort virtualKey, ushort scanCode, KeyAction action, bool extended = false,
        bool system = false, ushort textChar = 0)
    {
        VirtualKey = virtualKey;
        ScanCode = scanCode;
        Action = action;
        Extended = extended;
        System = system;
        TextChar = textChar;
    }

    /// <summary>Виртуальный код клавиши (VK_*).</summary>
    public ushort VirtualKey { get; set; }

    /// <summary>Скан-код физической клавиши.</summary>
    public ushort ScanCode { get; set; }

    /// <summary>Нажать или отпустить.</summary>
    public KeyAction Action { get; set; }

    /// <summary>Расширенная клавиша: правый Ctrl/Alt, стрелки, Insert/Delete/Home/End, Win, NumpadEnter.</summary>
    public bool Extended { get; set; }

    /// <summary>Системная клавиша (Alt, Win): формирует WM_SYSKEYDOWN.</summary>
    public bool System { get; set; }

    /// <summary>
    /// Готовый символ нажатия, если клавиша его даёт: клиент считает его в своей раскладке с
    /// учётом Shift/Caps и присылает вместе с нажатием.
    /// </summary>
    /// <remarks>
    /// Нужен для доставки ввода на защищённый рабочий стол сообщениями окна: там нет ни очереди
    /// ввода, ни состояния клавиатуры, поэтому единственный надёжный источник символа — клиент.
    /// Раньше символ вычислялся на сервере по пришедшим событиям Shift, и если событие Shift
    /// терялось (например, правый Shift приходил не тем кодом), заглавные не набирались.
    /// </remarks>
    public ushort TextChar { get; set; }

    public override CommandType CommandType => CommandType.Key;

    /// <summary>Поля в порядке записи.</summary>
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(KeyCommand).GetProperty(nameof(VirtualKey)),
        typeof(KeyCommand).GetProperty(nameof(ScanCode)),
        typeof(KeyCommand).GetProperty(nameof(Action)),
        typeof(KeyCommand).GetProperty(nameof(Extended)),
        typeof(KeyCommand).GetProperty(nameof(System)),
        typeof(KeyCommand).GetProperty(nameof(TextChar)),
    ];

    protected override PropertyInfo?[]? Schema => Fields;

    protected override string? Validate()
        => VirtualKey == 0 ? "нужен виртуальный код клавиши" : null;

    public override string ToString()
        => $"Клавиша vk=0x{VirtualKey:X2} scan=0x{ScanCode:X2} {Action}{(Extended ? " extended" : string.Empty)}{(System ? " system" : string.Empty)}";
}
