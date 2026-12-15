namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>Действие с кнопкой мыши: нажатие или отпускание.</summary>
/// <remarks>Имя не State: в WPF уже есть MouseButtonState, и совпадение имён путало бы привязки.</remarks>
/// <remarks>
/// Отдельное перечисление, а не bool: позже сюда добавится двойной щелчок и «зажатие с
/// задержкой», и раскладка команды от этого не сломается.
/// </remarks>
public enum MouseButtonAction : ushort
{
    /// <summary>Кнопка отпущена.</summary>
    Up = 0,

    /// <summary>Кнопка нажата.</summary>
    Down = 1,
}
