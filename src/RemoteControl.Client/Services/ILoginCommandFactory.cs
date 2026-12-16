using RemoteControl.Client.Models;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Client.Services;

/// <summary>
/// Сборка команды входа из сохранённого подключения.
/// </summary>
/// <remarks>
/// Интерфейс, чтобы модель интерфейса не собирала команду сама: в тестах можно проверить, что
/// для каждого способа входа собирается нужная команда, не поднимая окно.
/// </remarks>
public interface ILoginCommandFactory
{
    /// <summary>Собирает команду входа; <c>null</c> с причиной, если данных не хватает.</summary>
    LoginCommand? TryCreate(SavedConnection connection, out string error);

    /// <summary>Подпись способа входа для журнала и строки состояния.</summary>
    string Describe(LoginType loginType);
}