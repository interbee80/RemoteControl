namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>Состояние кнопки мыши: нажатие или отпускание.</summary>
/// <remarks>
/// Отдельное перечисление, а не bool: позже сюда добавится двойной щелчок и «зажатие с
/// задержкой», и раскладка команды от этого не сломается.
/// </remarks>
public enum MouseButtonState : ushort
{
    /// <summary>Кнопка отпущена.</summary>
    Up = 0,

    /// <summary>Кнопка нажата.</summary>
    Down = 1,
}
