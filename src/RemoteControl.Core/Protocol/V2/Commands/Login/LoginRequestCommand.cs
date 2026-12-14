using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.Login;

/// <summary>
/// Команда входа (<see cref="CommandType.LoginRequest"/>).
/// Данные: <c>[u8 тип входа][данные входа]</c>, где состав данных определяется типом.
/// </summary>
/// <remarks>
/// Раскладка:
/// <list type="bullet">
///   <item><c>ServerPassword</c> — строка: пароль сервера;</item>
///   <item><c>WindowsAccount</c> — две строки: логин, пароль;</item>
///   <item><c>KeyFile</c> — массив байтов: содержимое файла-ключа.</item>
/// </list>
/// Строки и массивы пишутся с префиксом длины u32 (§7). Хвост после известных полей
/// игнорируется — так новые поля (имя клиента, версия, желаемые права) добавляются
/// без смены команды.
/// </remarks>
/// <param name="Login">Данные входа одного из трёх поддерживаемых вариантов.</param>
public sealed record LoginRequestCommand(LoginData Login)
{
    /// <summary>Наименьший допустимый размер файла-ключа.</summary>
    public const int MinKeyFileBytes = 32;

    /// <summary>Наибольший допустимый размер файла-ключа.</summary>
    public const int MaxKeyFileBytes = 256;

    public CommandType Type => CommandType.LoginRequest;

    public byte[] Encode()
    {
        var writer = new CommandWriter();
        writer.WriteByte((byte)Login.Type);

        switch (Login)
        {
            case ServerPasswordLogin password:
                writer.WriteString(password.Password);
                break;

            case WindowsAccountLogin account:
                writer.WriteString(account.UserName);
                writer.WriteString(account.Password);
                break;

            case KeyFileLogin keyFile:
                writer.WriteBytes(keyFile.KeyBytes);
                break;

            default:
                throw new ArgumentException($"Неизвестный вариант данных входа: {Login.GetType().Name}.",
                    nameof(Login));
        }

        return writer.ToArray();
    }

    /// <summary>
    /// Разбирает данные команды. Возвращает <c>false</c> с причиной, если данные
    /// неполные, неизвестного типа или заведомо непригодны (пустой пароль, ключ не того
    /// размера): такой запрос не доводим до проверки учётных данных.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> data, out LoginRequestCommand? command, out string? error)
    {
        command = null;
        error = null;

        var reader = new CommandReader(data);
        if (!reader.TryReadByte(out var rawType))
        {
            error = "данные команды входа пусты";
            return false;
        }

        var type = (LoginType)rawType;
        switch (type)
        {
            case LoginType.ServerPassword:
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

                command = new LoginRequestCommand(new ServerPasswordLogin(password));
                break;
            }

            case LoginType.WindowsAccount:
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

                command = new LoginRequestCommand(new WindowsAccountLogin(userName, password));
                break;
            }

            case LoginType.KeyFile:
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

                command = new LoginRequestCommand(new KeyFileLogin(keyBytes.ToArray()));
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
}
