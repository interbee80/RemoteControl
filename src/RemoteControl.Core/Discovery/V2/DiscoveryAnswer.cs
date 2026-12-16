using System.Net;

namespace RemoteControl.Core.Discovery.V2;

/// <summary>
/// Ответ, полученный клиентом: кто ответил, что сказал и за сколько.
/// </summary>
/// <param name="Address">Адрес, с которого пришёл ответ.</param>
/// <param name="Response">Разобранный ответ сервера.</param>
/// <param name="RoundtripMs">Сколько миллисекунд прошло от запроса до ответа.</param>
public sealed record DiscoveryAnswer(IPAddress Address, DiscoveryResponse Response, double RoundtripMs)
{
    /// <summary>Когда ответ получен (UTC).</summary>
    public DateTime ReceivedUtc { get; init; } = DateTime.UtcNow;

    /// <summary>Адрес вместе с портом подключения — для журнала и подсказок.</summary>
    public string AddressText => $"{Address}:{Response.Port}";
}
