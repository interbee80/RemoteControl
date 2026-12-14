using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.Login;

/// <summary>
/// Результат входа (<see cref="CommandType.LoginResult"/>).
/// Данные: <c>[u8 статус][u32 длина текста][UTF-8 текст]</c>; текст может быть пустым.
/// </summary>
/// <param name="Status">Итог входа.</param>
/// <param name="Text">Пояснение для человека: причина отказа или замечание. Пишется в интерфейсе и журнале.</param>
public sealed record LoginResultCommand(LoginStatus Status, string? Text = null)
{
    public CommandType Type => CommandType.LoginResult;

    /// <summary>Вход выполнен.</summary>
    public bool IsSuccess => Status == LoginStatus.Ok;

    public byte[] Encode()
    {
        var writer = new CommandWriter();
        writer.WriteByte((byte)Status);
        writer.WriteString(Text);
        return writer.ToArray();
    }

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
        command = new LoginResultCommand(status, text.Length == 0 ? null : text);
        return true;
    }
}
