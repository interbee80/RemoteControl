namespace RemoteControl.Server.V2;

/// <summary>
/// Клавиша, нажатая в сеансе. Хранится целиком, а не одним кодом: расширенный флаг определяет,
/// какую физическую клавишу мы нажали, и отпускать нужно ровно её.
/// </summary>
/// <remarks>
/// Набор, а не счётчик: два Down одной клавиши — это одна запись, и при разрыве отпускаем её
/// один раз, даже если команд Down пришло сто.
/// </remarks>
internal readonly record struct PressedKey(ushort VirtualKey, ushort ScanCode, bool Extended, bool System,
    ushort TextChar = 0)
{
    public override string ToString()
        => $"vk=0x{VirtualKey:X2} scan=0x{ScanCode:X2}{(Extended ? " extended" : string.Empty)}";
}
