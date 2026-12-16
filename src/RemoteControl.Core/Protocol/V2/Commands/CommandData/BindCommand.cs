using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Привязка соединения данных к сеансу (<see cref="Enums.CommandType.Bind"/>, клиент → сервер).
/// Данные: <c>[u16 вид потока][u32 длина токена][токен]</c>.
/// </summary>
/// <remarks>
/// Первая и обязательная команда на каждом соединении данных. Токен выдаёт сервер при входе
/// (<see cref="LoginResultCommand.Token"/>), поэтому отдельного входа здесь нет: пароль и ключ
/// передаются один раз, на управляющем соединении. Поток одного вида открывается одним
/// токеном один раз — повторная привязка отклоняется, чтобы по украденному токену нельзя было
/// подменить уже работающий поток.
/// </remarks>
public sealed class BindCommand : BaseCommandData
{
    /// <summary>Размер токена сеанса в байтах.</summary>
    public const int TokenBytes = 32;

    private static readonly PropertyInfo?[] Fields =
    [
        typeof(BindCommand).GetProperty(nameof(StreamKind)),
        typeof(BindCommand).GetProperty(nameof(Token)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private BindCommand()
    {
    }

    /// <param name="streamKind">Какой поток открывает это соединение.</param>
    /// <param name="token">Токен сеанса, полученный при входе (32 байта).</param>
    public BindCommand(DataStreamKind streamKind, ReadOnlySpan<byte> token)
    {
        StreamKind = streamKind;
        Token = token.ToArray();
        ThrowIfInvalid();
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.Bind;

    /// <summary>Какой поток открывает соединение.</summary>
    public DataStreamKind StreamKind { get; private set; }

    /// <summary>Токен сеанса.</summary>
    public byte[] Token { get; private set; } = [];

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    /// <inheritdoc />
    protected override string? Validate()
    {
        if (StreamKind == DataStreamKind.Unknown)
        {
            return "вид потока не указан";
        }

        if (Token.Length != TokenBytes)
        {
            return $"токен сеанса должен быть {TokenBytes} байт, а пришло {Token.Length}";
        }

        return null;
    }

    public override string ToString() => $"привязка потока {StreamKind}";
}
