using RemoteControl.Client.Extension;
using RemoteControl.Client.Services;

namespace RemoteControl.Client;

/// <summary>
/// Композиционный корень клиента: собирает зависимости один раз и раздаёт их окнам.
/// </summary>
/// <remarks>
/// Оконные классы не создают зависимости сами и не берут их из статики — всё приходит сюда.
/// Так подменяемое (захват курсора, перевод координат, сборка команды входа) можно заменить в
/// тестах и в быстром просмотре, не трогая окна.
/// </remarks>
public sealed class ClientServices
{
    public ClientServices(IMouseClip? mouseClip = null, ILoginCommandFactory? loginCommandFactory = null,
        IEmbeddedUpdatePackage? updatePackage = null)
    {
        MouseClip = mouseClip ?? new MouseClip();
        LoginCommandFactory = loginCommandFactory ?? new LoginCommandFactory();
        UpdatePackage = updatePackage ?? new EmbeddedUpdatePackage();
    }

    /// <summary>Захват указателя в области удалённого экрана.</summary>
    public IMouseClip MouseClip { get; }

    /// <summary>Сборка команды входа по сохранённому подключению.</summary>
    public ILoginCommandFactory LoginCommandFactory { get; }

    /// <summary>Встроенный пакет обновления сервера.</summary>
    public IEmbeddedUpdatePackage UpdatePackage { get; }
}