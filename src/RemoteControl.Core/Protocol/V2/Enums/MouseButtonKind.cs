namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>
/// Кнопка мыши, нажатие на которую передаётся серверу.
/// </summary>
/// <remarks>
/// Своя нумерация, а не константы Win32: константы MOUSEEVENTF_* смешивают кнопку с
/// направлением (LEFTDOWN/LEFTUP), поэтому «кнопка + Up/Down» ими не описывается, а
/// VK_* — это коды клавиш, не кнопок. Числа на проводе не меняются никогда, к Win32 они
/// привязываются уже на сервере: Left/Right/Middle — обычные, XButton1/XButton2 — боковые.
/// </remarks>
public enum MouseButtonKind : ushort
{
    /// <summary>Левая кнопка.</summary>
    Left = 1,

    /// <summary>Правая кнопка.</summary>
    Right = 2,

    /// <summary>Средняя кнопка (колесо как кнопка).</summary>
    Middle = 3,

    /// <summary>Системная боковая кнопка 1 (обычно «назад»).</summary>
    XButton1 = 4,

    /// <summary>Системная боковая кнопка 2 (обычно «вперёд»).</summary>
    XButton2 = 5,
}
