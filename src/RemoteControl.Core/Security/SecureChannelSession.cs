using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RemoteControl.Core.Security;

/// <summary>
/// Защищённый канал поверх TCP: эфемерный обмен ключами и AES-128-GCM.
/// </summary>
/// <remarks>
/// Устройство повторяет TLS 1.3 в минимуме: обе стороны генерируют **свою** пару ключей на каждую
/// сессию, обмениваются открытыми частями, выводят общий секрет по ECDH и дальше говорят кадрами
/// AES-128-GCM (набор <c>TLS_AES_128_GCM_SHA256</c>). Ни один другой пакет до обмена не принимается
/// и не отправляется — это проверяет вызывающая сторона, а сам канал до обмена нерабочий.
/// <para>
/// Ключи живут только в памяти этой сессии и никуда не пишутся: после разрыва соединения они
/// теряются, и следующий сеанс начинает с новой пары. Поэтому записанный трафик нельзя расшифровать
/// позже, даже зная долговременные секреты (свойство forward secrecy).
/// </para>
/// <para>
/// Чего здесь **нет**: аутентификации сторон. ECDH без привязки к паролю, файлу-ключу или
/// сертификату защищает от подслушивания, но не от активного посредника. Привязка делается уровнем
/// выше — она связывает обмен с уже проверенным секретом входа.
/// </para>
/// </remarks>
public sealed class SecureChannelSession : IDisposable
{
    /// <summary>Набор шифров канала — тот же, что у TLS 1.3 с AES-128-GCM.</summary>
    public const string CipherSuite = "TLS_AES_128_GCM_SHA256";

    /// <summary>Размер ключа AES-128 и метки аутентификации GCM.</summary>
    private const int KeySize = 16;

    private const int TagSize = 16;

    private const int NonceSize = 12;

    private readonly AesGcm _send;

    private readonly AesGcm _receive;

    private readonly byte[] _sendNonce = new byte[NonceSize];

    private readonly byte[] _receiveNonce = new byte[NonceSize];

    private ulong _sendCounter;

    private ulong _receiveCounter;

    private SecureChannelSession(byte[] clientToServer, byte[] serverToClient, bool isServer)
    {
        // Направление задаётся ролью: сервер отправляет ключом «сервер → клиент», клиент — наоборот.
        // Иначе стороны зашифруют одним ключом и не прочтут друг друга.
        IsServer = isServer;
        _send = new AesGcm(isServer ? serverToClient : clientToServer, TagSize);
        _receive = new AesGcm(isServer ? clientToServer : serverToClient, TagSize);
    }

    /// <summary>Сторона канала: сервер или клиент.</summary>
    public bool IsServer { get; }

    /// <summary>
    /// Канал привязан к общему секрету: стороны подтвердили знание пароля или файла-ключа.
    /// </summary>
    public bool IsAuthenticated { get; private set; }

    /// <summary>Отпечаток общего секрета — для журнала, чтобы сверять стороны глазами.</summary>
    public string Fingerprint { get; private init; } = string.Empty;

    /// <summary>
    /// Первое, что происходит после установления TCP: обмен открытыми ключами и вывод ключей канала.
    /// </summary>
    /// <param name="stream">Уже установленное TCP-соединение (TLS поверх него не нужен).</param>
    /// <param name="isServer">Сторона канала.</param>
    /// <param name="cancellationToken">Отмена.</param>
    /// <param name="preshared">
    /// Общий секрет сторон. По умолчанию — зашитый в сборку <see cref="ChannelPresharedKey"/>:
    /// посредник, у которого нет нашей сборки, получит другие ключи и не подтвердит себя.
    /// Явный секрет (пароль, файл-ключ) усиливает привязку; пустой массив — канал без привязки.
    /// </param>
    public static async Task<SecureChannelSession> HandshakeAsync(Stream stream, bool isServer,
        byte[]? preshared = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        // Без явного секрета берём зашитый в сборку: канал обязан быть привязан к приложению, а не
        // подниматься «просто так». Пустой массив можно передать намеренно, но это уже осознанный
        // выбор вызывающего кода (и он виден по IsAuthenticated).
        var secret = preshared ?? ChannelPresharedKey.Value;

        using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ownPublic = own.ExportSubjectPublicKeyInfo();

        // Обе стороны сначала отправляют свою открытую часть, потом читают чужую: порядок один и тот
        // же, поэтому рукопожатие не зависит от того, кто подключился первым.
        await SecureChannelFraming.WriteAsync(stream, ownPublic, cancellationToken).ConfigureAwait(false);
        var peerPublic = await SecureChannelFraming.ReadAsync(stream, cancellationToken).ConfigureAwait(false);

        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerPublic, out _);

        var shared = own.DeriveKeyMaterial(peer.PublicKey);
        try
        {
            // Порядок открытых частей обязан быть одинаковым у обеих сторон, иначе соль и номер кадра
            // разойдутся и ключи получатся разными. Поэтому всегда «клиент ‖ сервер», а роль решает,
            // какая часть чья.
            var clientPublic = isServer ? peerPublic : ownPublic;
            var serverPublic = isServer ? ownPublic : peerPublic;

            // Соль — обе открытые части: ключ привязан к конкретной паре сессий, а не к «какому-то»
            // обмену, поэтому повторное использование чужого обмена ничего не даёт.
            var salt = SHA256.HashData([.. clientPublic, .. serverPublic, .. secret]);
            var material = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, KeySize * 2, salt,
                "RemoteControl session keys v1"u8.ToArray());

            var clientToServer = material[..KeySize];
            var serverToClient = material[KeySize..];
            var session = new SecureChannelSession(clientToServer, serverToClient, isServer)
            {
                Fingerprint = Convert.ToHexString(SHA256.HashData(material))[..16],
            };

            session.InitializeNonces(clientPublic, serverPublic);
            CryptographicOperations.ZeroMemory(shared);

            // Подтверждение сторон: каждый доказывает, что знает общий секрет, иначе ключи не сошлись
            // бы. Посредник без секрета не расшифрует подтверждение и получит разрыв на этом шаге.
            await session.ConfirmAsync(stream, isServer, cancellationToken).ConfigureAwait(false);
            session.IsAuthenticated = secret.Length > 0;
            return session;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    /// <summary>
    /// Обмен подтверждениями: каждая сторона шлёт запечатанную метку своей роли, а читает чужую.
    /// </summary>
    /// <remarks>
    /// Без этого шага канал шифрует, но не удостоверяет: посредник сходится с каждой стороной на
    /// своих ключах и спокойно читает трафик. С привязкой к секрету его ключи не совпадут, чужое
    /// подтверждение не расшифруется, и рукопожатие рвётся до передачи данных.
    /// </remarks>
    private async Task ConfirmAsync(Stream stream, bool isServer, CancellationToken cancellationToken)
    {
        var ownMark = isServer ? "server"u8.ToArray() : "client"u8.ToArray();
        var expected = isServer ? "client"u8.ToArray() : "server"u8.ToArray();

        var frame = Seal(ownMark);
        await SecureChannelFraming.WriteAsync(stream, frame, cancellationToken).ConfigureAwait(false);

        var peerFrame = await SecureChannelFraming.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        if (!TryOpen(peerFrame, out var peerMark) || !peerMark.AsSpan().SequenceEqual(expected))
        {
            throw new CryptographicException(
                "Подтверждение стороны не принято: канал не привязан к общему секрету. " +
                "Возможен посредник или неверный пароль (файл-ключ).");
        }
    }

    /// <summary>Шифрует очередной пакет протокола: кадр = шифротекст и метка, без открытого номера.</summary>
    public byte[] Seal(ReadOnlySpan<byte> plaintext)
    {
        var frame = new byte[plaintext.Length + TagSize];
        Span<byte> nonce = stackalloc byte[NonceSize];
        BuildNonce(_sendNonce, _sendCounter, nonce);
        _send.Encrypt(nonce, plaintext, frame.AsSpan(0, plaintext.Length),
            frame.AsSpan(plaintext.Length, TagSize));
        _sendCounter++;
        return frame;
    }

    /// <summary>
    /// Расшифровывает кадр. <c>false</c> — кадр не принят: подмена, чужой ключ или нарушенный
    /// порядок. Номер сдвигается только при успехе, поэтому испорченный кадр не ломает следующие.
    /// </summary>
    public bool TryOpen(ReadOnlySpan<byte> frame, out byte[] plaintext)
    {
        plaintext = [];
        if (frame.Length < TagSize)
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[NonceSize];
        BuildNonce(_receiveNonce, _receiveCounter, nonce);

        var result = new byte[frame.Length - TagSize];
        try
        {
            _receive.Decrypt(nonce, frame[..^TagSize], frame[^TagSize..], result);
        }
        catch (CryptographicException)
        {
            return false;
        }

        _receiveCounter++;
        plaintext = result;
        return true;
    }
    /// <inheritdoc />
    public void Dispose()
    {
        _send.Dispose();
        _receive.Dispose();
    }

    /// <summary>
    /// Начальные значения номера кадра берутся из открытых ключей: у каждой сессии свой отсчёт, и
    /// кадры двух разных сеансов не совпадают даже при одинаковом ключе.
    /// </summary>
    private void InitializeNonces(byte[] clientPublic, byte[] serverPublic)
    {
        var seed = SHA256.HashData([.. clientPublic, .. serverPublic]);

        // Направления нумеруются ролью: у клиента отправка — «клиент → сервер», у сервера приём —
        // она же. Иначе стороны возьмут разные отсчёты и не прочтут друг друга.
        var clientToServer = seed.AsSpan(0, NonceSize);
        var serverToClient = seed.AsSpan(NonceSize, NonceSize);
        var send = IsServer ? serverToClient : clientToServer;
        var receive = IsServer ? clientToServer : serverToClient;
        send.CopyTo(_sendNonce);
        receive.CopyTo(_receiveNonce);
        CryptographicOperations.ZeroMemory(seed);
    }

    private static void BuildNonce(byte[] prefix, ulong counter, Span<byte> destination)
    {
        prefix.AsSpan(0, 4).CopyTo(destination);
        BinaryPrimitives.WriteUInt64BigEndian(destination[4..], counter);
    }
}
