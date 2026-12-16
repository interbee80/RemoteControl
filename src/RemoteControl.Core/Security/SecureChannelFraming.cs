using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RemoteControl.Core.Security;

/// <summary>
/// Рамка рукопожатия защищённого канала: длина открытого ключа и сам ключ.
/// </summary>
/// <remarks>
/// Отдельный от команд протокола формат: рукопожатие идёт **до** любого обмена командами, и его
/// кадры не шифруются — иначе нечего было бы расшифровывать. Длина ограничена, чтобы чужая
/// программа не заставила выделить гигабайт памяти.
/// </remarks>
internal static class SecureChannelFraming
{
    /// <summary>Предел длины открытого ключа: с запасом больше ключа P-256.</summary>
    private const int MaxKeyBytes = 4096;

    public static async Task WriteAsync(Stream stream, byte[] payload, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);

        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxKeyBytes)
        {
            throw new CryptographicException($"Недопустимая длина открытого ключа в рукопожатии: {length}.");
        }

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }
}
