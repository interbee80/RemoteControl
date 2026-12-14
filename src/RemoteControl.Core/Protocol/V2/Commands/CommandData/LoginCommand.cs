using RemoteControl.Core.Metrics;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Данные команды входа (<see cref="Enums.CommandType.LoginRequest"/>):
/// <c>[u16 тип входа][данные входа]</c>, где состав данных определяется типом входа.
/// </summary>
/// <remarks>
/// Три конструктора — три способа входа:
/// <list type="bullet">
///   <item><c>LoginCommand(string password)</c> — пароль сервера;</item>
///   <item><c>LoginCommand(string userName, string password)</c> — учётная запись Windows сервера;</item>
///   <item><c>LoginCommand(byte[] keyBytes)</c> — содержимое файла-ключа.</item>
/// </list>
/// Заведомо непригодные данные конструктор не принимает (пустой пароль, пустой логин,
/// ключ не того размера): ошибка видна там, где её допустили, а не через круг по сети.
/// Разбор того, что пришло из сети, делает <see cref="TryDecode"/> — с теми же правилами.
/// </remarks>
public sealed class LoginCommand : BaseCommandData
{
    /// <summary>Наименьший допустимый размер файла-ключа.</summary>
    public const int MinKeyFileBytes = 32;

    /// <summary>Наибольший допустимый размер файла-ключа.</summary>
    public const int MaxKeyFileBytes = 256;

    private readonly byte[] _keyBytes;

    /// <summary>Вход по статическому паролю сервера.</summary>
    /// <param name="password">Пароль сервера, заданный при установке.</param>
    public LoginCommand(string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("Пароль сервера не может быть пустым.", nameof(password));
        }

        LoginType = Enums.LoginType.ServerPassword;
        Password = password;
        _keyBytes = [];
    }

    /// <summary>Вход по учётной записи Windows сервера, входящей в группу «Администраторы».</summary>
    /// <param name="userName">Логин учётной записи на сервере.</param>
    /// <param name="password">Пароль учётной записи; пустой допустим — у учётной записи его может не быть.</param>
    public LoginCommand(string userName, string password)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("Логин учётной записи не может быть пустым.", nameof(userName));
        }

        LoginType = Enums.LoginType.WindowsAccount;
        UserName = userName;
        Password = password ?? string.Empty;
        _keyBytes = [];
    }

    /// <summary>Вход по файлу-ключу: содержимое файла целиком.</summary>
    /// <param name="keyBytes">Содержимое файла-ключа, 32…256 байт.</param>
    public LoginCommand(byte[] keyBytes)
    {
        ArgumentNullException.ThrowIfNull(keyBytes);
        if (keyBytes.Length < MinKeyFileBytes || keyBytes.Length > MaxKeyFileBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(keyBytes), keyBytes.Length,
                $"Размер файла-ключа должен быть {MinKeyFileBytes}…{MaxKeyFileBytes} байт.");
        }

        LoginType = Enums.LoginType.KeyFile;
        _keyBytes = keyBytes;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.LoginRequest;

    /// <summary>Каким способом выполняется вход.</summary>
    public LoginType LoginType { get; }

    /// <summary>Логин учётной записи (только для входа по учётной записи).</summary>
    public string UserName { get; } = string.Empty;

    /// <summary>Пароль (для входа по паролю сервера и по учётной записи).</summary>
    public string Password { get; } = string.Empty;

    /// <summary>Содержимое файла-ключа (только для входа по ключу).</summary>
    public byte[] KeyBytes => _keyBytes;

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var writer = new CommandWriter();
        writer.WriteUInt16((ushort)LoginType);

        switch (LoginType)
        {
            case Enums.LoginType.ServerPassword:
                writer.WriteString(Password);
                break;

            case Enums.LoginType.WindowsAccount:
                writer.WriteString(UserName);
                writer.WriteString(Password);
                break;

            case Enums.LoginType.KeyFile:
                writer.WriteBytes(_keyBytes);
                break;

            default:
                throw new InvalidOperationException($"Неизвестный способ входа: {LoginType}.");
        }

        return writer.ToArray();
    }

    /// <summary>
    /// Разбирает данные команды входа, пришедшие из сети. Возвращает <c>false</c> с причиной,
    /// если данные неполные, неизвестного типа или заведомо непригодны: такой запрос не
    /// доводится до проверки учётных данных.
    /// </summary>
    /// <summary>
    /// Разбирает данные команды. Неудачный разбор учитывается в метриках как «не разобрана»:
    /// иначе кривые данные терялись бы молча.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> data, out LoginCommand? command, out string? error)
    {
        if (TryDecodeCore(data, out command, out error))
        {
            return true;
        }

        RemoteControlMetrics.RecordCommand(Enums.CommandType.LoginRequest, CommandFlow.Failed, data.Length);
        return false;
    }

    private static bool TryDecodeCore(ReadOnlySpan<byte> data, out LoginCommand? command, out string? error)
    {
        command = null;
        error = null;

        var reader = new CommandReader(data);
        if (!reader.TryReadUInt16(out var rawType))
        {
            error = "данные команды входа пусты";
            return false;
        }

        switch ((Enums.LoginType)rawType)
        {
            case Enums.LoginType.ServerPassword:
            {
                if (!reader.TryReadString(out var password))
                {
                    error = "пароль не передан или имеет неверную длину";
                    return false;
                }

                if (password.Length == 0)
                {
                    error = "пароль пуст";
                    return false;
                }

                command = new LoginCommand(password);
                break;
            }

            case Enums.LoginType.WindowsAccount:
            {
                if (!reader.TryReadString(out var userName) || !reader.TryReadString(out var password))
                {
                    error = "логин или пароль не переданы";
                    return false;
                }

                if (userName.Length == 0)
                {
                    error = "логин пуст";
                    return false;
                }

                command = new LoginCommand(userName, password);
                break;
            }

            case Enums.LoginType.KeyFile:
            {
                if (!reader.TryReadBytes(out var keyBytes))
                {
                    error = "содержимое файла-ключа не передано";
                    return false;
                }

                if (keyBytes.Length < MinKeyFileBytes || keyBytes.Length > MaxKeyFileBytes)
                {
                    error = $"размер файла-ключа {keyBytes.Length} байт вне пределов " +
                            $"{MinKeyFileBytes}…{MaxKeyFileBytes}";
                    return false;
                }

                command = new LoginCommand(keyBytes.ToArray());
                break;
            }

            default:
                error = $"неизвестный способ входа: {rawType}";
                return false;
        }

        // Хвост данных — расширение новой версией, а не ошибка.
        reader.SkipRemaining();
        return true;
    }

    /// <summary>Описание для журнала и интерфейса — без секретов.</summary>
    public override string ToString() => LoginType switch
    {
        Enums.LoginType.ServerPassword => "вход по паролю сервера",
        Enums.LoginType.WindowsAccount => $"вход по учётной записи «{UserName}»",
        Enums.LoginType.KeyFile => $"вход по файлу-ключу ({_keyBytes.Length} байт)",
        _ => "вход",
    };
}
