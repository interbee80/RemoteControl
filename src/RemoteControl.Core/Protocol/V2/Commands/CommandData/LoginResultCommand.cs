using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Данные результата входа (<see cref="Enums.CommandType.LoginResult"/>):
/// <c>[u16 статус][u32 длина текста][UTF-8 текст]</c>; текст может быть пустым.
/// </summary>
public sealed class LoginResultCommand : BaseCommandData
{
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(LoginResultCommand).GetProperty(nameof(Status)),
        typeof(LoginResultCommand).GetProperty(nameof(Text)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private LoginResultCommand()
    {
    }

    /// <param name="status">Итог входа.</param>
    /// <param name="text">Пояснение для человека: причина отказа или замечание.</param>
    public LoginResultCommand(LoginStatus status, string? text = null)
    {
        Status = status;
        Text = string.IsNullOrEmpty(text) ? string.Empty : text;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.LoginResult;

    /// <summary>Итог входа.</summary>
    public LoginStatus Status { get; private set; }

    /// <summary>Пояснение для человека; пустая строка — пояснения нет.</summary>
    public string Text { get; private set; } = string.Empty;

    /// <summary>Вход выполнен.</summary>
    public bool IsSuccess => Status == LoginStatus.Ok;

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    public override string ToString()
        => Text.Length == 0 ? $"результат входа: {Status}" : $"результат входа: {Status} («{Text}»)";
}
