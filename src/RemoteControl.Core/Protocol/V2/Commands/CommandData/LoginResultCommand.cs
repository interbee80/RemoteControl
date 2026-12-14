using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Данные результата входа (<see cref="Enums.CommandType.LoginResult"/>):
/// <c>[u16 статус][u32 длина токена][токен][u32 длина текста][UTF-8 текст]</c>.
/// </summary>
/// <remarks>
/// При успешном входе сервер выдаёт токен сеанса — им открываются соединения данных
/// (<see cref="BindCommand"/>). Пароль и ключ передаются только здесь, один раз; на
/// соединениях данных их нет.
/// </remarks>
public sealed class LoginResultCommand : BaseCommandData
{
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(LoginResultCommand).GetProperty(nameof(Status)),
        typeof(LoginResultCommand).GetProperty(nameof(Token)),
        typeof(LoginResultCommand).GetProperty(nameof(Text)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private LoginResultCommand()
    {
    }

    /// <param name="status">Итог входа.</param>
    /// <param name="text">Пояснение для человека: причина отказа или замечание.</param>
    /// <param name="token">Токен сеанса для соединений данных (обязателен при успехе).</param>
    public LoginResultCommand(LoginStatus status, string? text = null, ReadOnlySpan<byte> token = default)
    {
        Status = status;
        Text = string.IsNullOrEmpty(text) ? string.Empty : text;
        Token = token.ToArray();
        ThrowIfInvalid();
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.LoginResult;

    /// <summary>Итог входа.</summary>
    public LoginStatus Status { get; private set; }

    /// <summary>Токен сеанса для соединений данных; пусто при отказе.</summary>
    public byte[] Token { get; private set; } = [];

    /// <summary>Пояснение для человека; пустая строка — пояснения нет.</summary>
    public string Text { get; private set; } = string.Empty;

    /// <summary>Вход выполнен.</summary>
    public bool IsSuccess => Status == LoginStatus.Ok;

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    /// <inheritdoc />
    protected override string? Validate()
    {
        if (Token.Length != 0 && Token.Length != BindCommand.TokenBytes)
        {
            return $"токен сеанса должен быть {BindCommand.TokenBytes} байт или пустым, а пришло {Token.Length}";
        }

        if (IsSuccess && Token.Length == 0)
        {
            return "при успешном входе сервер обязан выдать токен сеанса";
        }

        return null;
    }

    public override string ToString()
        => Text.Length == 0 ? $"результат входа: {Status}" : $"результат входа: {Status} («{Text}»)";
}
