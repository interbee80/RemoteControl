using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Protocol.V2.Protocols;

namespace RemoteControl.Server.V2;

/// <summary>
/// Протокол обмена между службой и сервером экрана внутри машины: те же команды v2, но без
/// ограничений по ролям.
/// </summary>
/// <remarks>
/// Ограничения ролей нужны на границе с клиентом — там незнакомый собеседник. Здесь собеседник
/// свой: канал именованный, права только у SYSTEM и «Администраторов», имя со случайным
/// идентификатором. Поэтому политика простая: пропускается всё, что умеет протокол, а порядок
/// проверок (вход, привязка) остаётся на стороне службы.
/// </remarks>
public sealed class RelayCommandProtocol : CommandProtocol
{
    protected override bool IsAllowed(CommandType type, CommandFlow flow) => true;
}
