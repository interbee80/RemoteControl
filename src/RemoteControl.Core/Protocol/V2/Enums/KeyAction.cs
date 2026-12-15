namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>Что делать с клавишей: нажать или отпустить.</summary>
/// <remarks>
/// Перечисление, а не <c>bool</c>: на проводе перечисления всегда u16, и это же имя
/// перекликается с <see cref="MouseButtonAction"/>. Зажатие — это Down без последующего Up;
/// автоповтор оставляет системе, отдельных состояний для него нет.
/// </remarks>
public enum KeyAction : ushort
{
    /// <summary>Клавиша отпущена.</summary>
    Up = 0,

    /// <summary>Клавиша нажата и остаётся нажатой до Up.</summary>
    Down = 1,
}
