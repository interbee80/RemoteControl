namespace RemoteControl.Core.Security;

/// <summary>
/// Договор о канале: обмен версиями сразу после TCP, до любого рукопожатия и любых команд.
/// </summary>
/// <remarks>
/// Шифрование включается только для серверов начиная с <see cref="SecureFromVersion"/>. Старые
/// серверы о новом канале не знают, и попытка рукопожатия для них — просто мусор в сокете, поэтому
/// первым делом стороны обмениваются ярлыком: четыре байта признака, номер версии обмена и строка
/// версии приложения. По версии сервера обе стороны одинаково решают, будет ли канал шифроваться.
/// <para>
/// Порядок один и тот же всегда: сервер присылает ярлык первым, клиент отвечает своим. Так клиент
/// узнаёт версию до того, как решит что-либо отправлять.
/// </para>
/// </remarks>
public static class ChannelNegotiation
{
    /// <summary>С этой версии сервера канал шифруется.</summary>
    public static readonly Version SecureFromVersion = new(3, 0, 0);

    /// <summary>Признак ярлыка в начале соединения.</summary>
    public const string Magic = "RCCH";

    /// <summary>Версия формата ярлыка — растёт, если меняется его состав.</summary>
    public const byte HelloProtocol = 1;

    /// <summary>Предел длины строки версии в ярлыке.</summary>
    private const int MaxVersionText = 64;

    /// <summary>
    /// Нужно ли шифровать канал при такой версии сервера.
    /// </summary>
    /// <param name="serverVersion">Версия сервера как строка («3.0.0»).</param>
    /// <remarks>
    /// Непонятная или пустая версия считается старой: лучше остаться на прежнем канале, чем
    /// сорвать соединение попыткой непонятного рукопожатия.
    /// </remarks>
    public static bool RequiresSecureChannel(string? serverVersion)
    {
        if (string.IsNullOrWhiteSpace(serverVersion))
        {
            return false;
        }

        return Version.TryParse(serverVersion, out var version) && version >= SecureFromVersion;
    }

    /// <summary>Пишет ярлык: признак, версия формата и строка версии приложения.</summary>
    public static async Task WriteHelloAsync(Stream stream, string appVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var text = System.Text.Encoding.UTF8.GetBytes(appVersion ?? string.Empty);
        if (text.Length > MaxVersionText)
        {
            Array.Resize(ref text, MaxVersionText);
        }

        var header = new byte[Magic.Length + 2];
        System.Text.Encoding.ASCII.GetBytes(Magic, header);
        header[Magic.Length] = HelloProtocol;
        header[Magic.Length + 1] = (byte)text.Length;

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(text, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Читает ярлык собеседника и возвращает его версию приложения.</summary>
    public static async Task<string> ReadHelloAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var header = new byte[Magic.Length + 2];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);

        var magic = System.Text.Encoding.ASCII.GetString(header, 0, Magic.Length);
        if (!string.Equals(magic, Magic, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Собеседник не поздоровался по-нашему (получено «{magic}»): это не наша программа " +
                "или версия обмена не поддерживается.");
        }

        if (header[Magic.Length] != HelloProtocol)
        {
            throw new InvalidDataException(
                $"Версия ярлыка {header[Magic.Length]} не поддерживается (ожидалась {HelloProtocol}).");
        }

        var length = header[Magic.Length + 1];
        if (length > MaxVersionText)
        {
            throw new InvalidDataException($"Слишком длинная строка версии в ярлыке: {length}.");
        }

        var text = new byte[length];
        if (length > 0)
        {
            await stream.ReadExactlyAsync(text, cancellationToken).ConfigureAwait(false);
        }

        return System.Text.Encoding.UTF8.GetString(text);
    }
}
