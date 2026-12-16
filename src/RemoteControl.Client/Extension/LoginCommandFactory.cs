using RemoteControl.Client.Models;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Client.Services;

/// <summary>
/// Превращает сохранённое подключение в команду входа: способ входа и его данные выбираются
/// по тому, что оператор указал в параметрах подключения.
/// </summary>
/// <remarks>
/// Отдельный класс, потому что это единственное место, где модель интерфейса встречается с
/// форматом команды. Держать такое в модели подключения значило бы научить её протоколу, а в
/// команде — знание про хранение паролей и ключей.
/// </remarks>
public sealed class LoginCommandFactory : ILoginCommandFactory
{
    /// <summary>
    /// Собирает команду входа. Возвращает <c>null</c> с причиной, если данных не хватает или
    /// файл-ключ в списке подключений испорчен.
    /// </summary>
    public LoginCommand? TryCreate(SavedConnection connection, out string error)
    {
        ArgumentNullException.ThrowIfNull(connection);
        error = string.Empty;

        switch (connection.LoginType)
        {
            case ClientLoginType.ServerPassword:
                if (connection.Password.Length == 0)
                {
                    error = "не задан пароль сервера";
                    return null;
                }

                return new LoginCommand(connection.Password);

            case ClientLoginType.WindowsAccount:
                if (connection.UserName.Trim().Length == 0 || connection.Password.Length == 0)
                {
                    error = "не заданы учётная запись и её пароль";
                    return null;
                }

                return new LoginCommand(connection.UserName.Trim(), connection.Password);

            case ClientLoginType.Key:
                if (connection.KeyBase64.Length == 0)
                {
                    error = "не указан файл-ключ";
                    return null;
                }

                try
                {
                    var keyBytes = Convert.FromBase64String(connection.KeyBase64);
                    return new LoginCommand(keyBytes);
                }
                catch (FormatException)
                {
                    error = "файл-ключ в списке подключений повреждён (не base64)";
                    return null;
                }

            default:
                error = $"способ входа {connection.LoginType} не поддерживается";
                return null;
        }
    }

    /// <summary>Подпись способа входа для журнала и строки состояния.</summary>
    public string Describe(LoginType loginType) => DescribeForLog(loginType);

    /// <summary>Подпись способа входа без создания фабрики — для журнала в моделях.</summary>
    public static string DescribeForLog(LoginType loginType) => loginType switch
    {
        LoginType.ServerPassword => "по паролю сервера",
        LoginType.WindowsAccount => "по учётной записи ПК",
        LoginType.KeyFile => "по файлу-ключу",
        _ => loginType.ToString(),
    };
}
