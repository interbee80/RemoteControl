namespace RemoteControl.Client.Shell;

/// <summary>Сохранённое подключение: имя для списка, адрес и порт.</summary>
/// <remarks>
/// Пароль здесь не хранится намеренно: он вводится при подключении. Так список подключений
/// можно показывать и передавать, не рискуя секретом.
/// </remarks>
public sealed class SavedConnection
{
    public string Name { get; set; } = string.Empty;

    public string Host { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 7451;

    /// <summary>Строка для списка: «Рабочий ПК — 192.168.1.10:7451».</summary>
    public string Caption => string.IsNullOrWhiteSpace(Name) ? $"{Host}:{Port}" : $"{Name} — {Host}:{Port}";

    public override string ToString() => Caption;
}
