using System.Reflection;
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
/// Раскладка зависит от содержимого, поэтому поля не описываются списком: сборка и разбор
/// переопределены. Проверка пригодности у обоих путей одна — <see cref="Validate"/>.
/// </remarks>
public sealed class LoginCommand : BaseCommandData
{
    /// <summary>Наименьший допустимый размер файла-ключа.</summary>
    public const int MinKeyFileBytes = 32;

    /// <summary>Наибольший допустимый размер файла-ключа.</summary>
    public const int MaxKeyFileBytes = 256;

    /// <summary>Для разбора: поля заполняет <see cref="TryReadFields"/>.</summary>
    private LoginCommand()
    {
    }

    /// <summary>Вход по статическому паролю сервера.</summary>
    /// <param name="password">Пароль сервера, заданный при установке.</param>
    public LoginCommand(string password)
    {
        LoginType = Enums.LoginType.ServerPassword;
        Password = password;
        ThrowIfInvalid();
    }

    /// <summary>Вход по учётной записи Windows сервера, входящей в группу «Администраторы».</summary>
    /// <param name="userName">Логин учётной записи на сервере.</param>
    /// <param name="password">Пароль учётной записи; пустой допустим — у учётной записи его может не быть.</param>
    public LoginCommand(string userName, string password)
    {
        LoginType = Enums.LoginType.WindowsAccount;
        UserName = userName;
        Password = password ?? string.Empty;
        ThrowIfInvalid();
    }

    /// <summary>Вход по файлу-ключу: содержимое файла целиком.</summary>
    /// <param name="keyBytes">Содержимое файла-ключа, 32…256 байт.</param>
    public LoginCommand(byte[] keyBytes)
    {
        LoginType = Enums.LoginType.KeyFile;
        KeyBytes = keyBytes ?? [];
        ThrowIfInvalid();
    }

    /// <inheritdoc />
    /// <summary>Раскладка зависит от содержимого — поля описываются вручную.</summary>
    protected override PropertyInfo?[]? Schema => null;

    public override CommandType CommandType => Enums.CommandType.LoginRequest;

    /// <summary>Каким способом выполняется вход.</summary>
    public LoginType LoginType { get; private set; }

    /// <summary>Логин учётной записи (только для входа по учётной записи).</summary>
    public string UserName { get; private set; } = string.Empty;

    /// <summary>Пароль (для входа по паролю сервера и по учётной записи).</summary>
    public string Password { get; private set; } = string.Empty;

    /// <summary>Содержимое файла-ключа (только для входа по ключу).</summary>
    public byte[] KeyBytes { get; private set; } = [];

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
                writer.WriteBytes(KeyBytes);
                break;

            default:
                throw new InvalidOperationException($"Неизвестный способ входа: {LoginType}.");
        }

        return writer.ToArray();
    }

    /// <inheritdoc />
    protected override bool TryReadFields(ref CommandReader reader, out string? error)
    {
        error = null;

        if (!reader.TryReadUInt16(out var rawType))
        {
            error = "данные команды входа пусты";
            return false;
        }

        LoginType = (LoginType)rawType;
        switch (LoginType)
        {
            case Enums.LoginType.ServerPassword:
                if (!reader.TryReadString(out var password))
                {
                    error = "пароль не передан или имеет неверную длину";
                    return false;
                }

                Password = password;
                break;

            case Enums.LoginType.WindowsAccount:
                if (!reader.TryReadString(out var userName) || !reader.TryReadString(out var accountPassword))
                {
                    error = "логин или пароль не переданы";
                    return false;
                }

                UserName = userName;
                Password = accountPassword;
                break;

            case Enums.LoginType.KeyFile:
                if (!reader.TryReadBytes(out var keyBytes))
                {
                    error = "содержимое файла-ключа не передано";
                    return false;
                }

                KeyBytes = keyBytes.ToArray();
                break;

            default:
                error = $"неизвестный способ входа: {rawType}";
                return false;
        }

        // Хвост данных — расширение новой версией, а не ошибка.
        reader.SkipRemaining();
        return true;
    }

    /// <inheritdoc />
    protected override string? Validate()
    {
        switch (LoginType)
        {
            case Enums.LoginType.ServerPassword:
                return Password.Length == 0 ? "пароль пуст" : null;

            case Enums.LoginType.WindowsAccount:
                return string.IsNullOrWhiteSpace(UserName) ? "логин пуст" : null;

            case Enums.LoginType.KeyFile:
                return KeyBytes.Length is < MinKeyFileBytes or > MaxKeyFileBytes
                    ? $"размер файла-ключа {KeyBytes.Length} байт вне пределов {MinKeyFileBytes}…{MaxKeyFileBytes}"
                    : null;

            default:
                return $"неизвестный способ входа: {(ushort)LoginType}";
        }
    }

    /// <summary>Описание для журнала и интерфейса — без секретов.</summary>
    public override string ToString() => LoginType switch
    {
        Enums.LoginType.ServerPassword => "вход по паролю сервера",
        Enums.LoginType.WindowsAccount => $"вход по учётной записи «{UserName}»",
        Enums.LoginType.KeyFile => $"вход по файлу-ключу ({KeyBytes.Length} байт)",
        _ => "вход",
    };
}
