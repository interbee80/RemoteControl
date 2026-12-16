using RemoteControl.Core.Update;

namespace RemoteControl.Client.Services;

/// <summary>
/// Встроенный в клиент пакет обновления сервера.
/// </summary>
/// <remarks>
/// Интерфейс, чтобы обновление сервера можно было проверить без чтения сборки клиента: в тестах
/// подставляется свой пакет.
/// </remarks>
public interface IEmbeddedUpdatePackage
{
    /// <summary>Достаёт пакет и его манифест; <c>false</c>, если пакета нет или он испорчен.</summary>
    bool TryGet(out byte[] package, out UpdateManifest? manifest);

    /// <summary>Версия пакета или <c>null</c>, если пакета нет.</summary>
    string? Version { get; }
}