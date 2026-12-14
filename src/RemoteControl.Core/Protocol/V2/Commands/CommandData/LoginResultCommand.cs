using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Данные результата входа (<see cref="Enums.CommandType.LoginResult"/>):
/// <c>[u8 статус][u32 длина текста][UTF-8 текст]</c>; текст может быть пустым.
/// </summary>
public sealed class LoginResultCommand : BaseCommandData
{
    /// <param name="status">Итог входа.</param>
    /// <param name="text">Пояснение для человека: причина отказа или замечание.</param>
    public LoginResultCommand(LoginStatus status, string? text = null)
    {
        Status = status;
        Text = string.IsNullOrEmpty(text) ? null : text;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.LoginResult;

    /// <summary>Итог входа.</summary>
    public LoginStatus Status { get; }

    /// <summary>Пояснение для человека или <c>null</c>.</summary>
    public string? Text { get; }

    /// <summary>Вход выполнен.</summary>
    public bool IsSuccess => Status == LoginStatus.Ok;

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var writer = new CommandWriter();
        writer.WriteByte((byte)Status);
        writer.WriteString(Text);
        return writer.ToArray();
    }

    /// <summary>Разбирает данные результата входа, пришедшие из сети.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> data, out LoginResultCommand? command, out string? error)
    {
        command = null;
        error = null;

        var reader = new CommandReader(data);
        if (!reader.TryReadByte(out var rawStatus))
        {
            error = "данные результата входа пусты";
            return false;
        }

        if (!reader.TryReadString(out var text))
        {
            error = "текст результата входа имеет неверную длину";
            return false;
        }

        var status = (LoginStatus)rawStatus;
        if (status > LoginStatus.ServerError)
        {
            // Неизвестный статус не ломает обмен: считаем попытку неудачной и говорим об этом.
            error = $"неизвестный статус входа: {rawStatus}";
            return false;
        }

        reader.SkipRemaining();
        command = new LoginResultCommand(status, text);
        return true;
    }

    public override string ToString()
        => Text is null ? $"результат входа: {Status}" : $"результат входа: {Status} («{Text}»)";
}
