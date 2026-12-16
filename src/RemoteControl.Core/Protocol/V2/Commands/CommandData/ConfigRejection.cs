using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;
/// <summary>Поле настройки, которое сервер не принял как есть.</summary>
/// <param name="Field">Идентификатор поля.</param>
/// <param name="Reason">Почему значение не применено (или применено не как прислано).</param>
public readonly record struct ConfigRejection(TransferConfigField Field, ConfigRejectReason Reason)
{
    public override string ToString() => $"{Field}: {Reason}";
}