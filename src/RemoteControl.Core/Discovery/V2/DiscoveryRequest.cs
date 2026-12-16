namespace RemoteControl.Core.Discovery.V2;

/// <summary>
/// Запрос «кто здесь сервер RemoteControl»: уходит в сеть широковещательно или конкретному
/// адресу — форма одна, поэтому ответчик разбирает оба случая одинаково.
/// </summary>
public sealed class DiscoveryRequest
{
    /// <summary>Метка протокола: чужие датаграммы на этом порту отсекаются.</summary>
    public string Magic { get; set; } = DiscoveryWire.Magic;

    /// <summary>Версия формата.</summary>
    public int Version { get; set; } = DiscoveryWire.Version;

    /// <summary>
    /// Случайное значение: сервер обязан вернуть его в ответе, чтобы клиент отбросил чужие
    /// ответы — например, от сервера, ответившего на прошлый запрос.
    /// </summary>
    public string Nonce { get; set; } = string.Empty;

    /// <summary>Имя клиента: попадает в журнал сервера, на ответ не влияет.</summary>
    public string? ClientName { get; set; }

    /// <summary>Версия клиента — та же цель.</summary>
    public string? ClientVersion { get; set; }
}
