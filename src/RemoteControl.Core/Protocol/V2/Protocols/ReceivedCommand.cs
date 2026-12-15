using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Protocols;

/// <summary>
/// Принятая команда, которую ещё некому было отдать: придержана до первого подписчика.
/// </summary>
/// <remarks>
/// Появляется только на стыке «данные уже пришли, обработчик ещё не подключён» — это окно
/// в несколько микросекунд сразу после запуска цикла приёма. Именно в него попадает вход,
/// отправленный клиентом сразу после рукопожатия.
/// </remarks>
internal readonly record struct ReceivedCommand(CommandType Type, byte[] Data);
