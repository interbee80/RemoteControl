using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Ответ на заявку об обновлении (<see cref="Enums.CommandType.UpdateDecision"/>,
/// сервер → клиент). Данные: <c>[u16 статус][u32 номер передачи][строка пояснение]</c>.
/// </summary>
/// <remarks>
/// При <see cref="UpdateStatus.Accepted"/> сервер выдаёт номер передачи: им помечаются куски
/// пакета и подтверждение. Если обновление уже идёт, клиент получает <c>Busy</c> — и не
/// пытается «пробиться», потому что применяющий обновление сервер перезапустится сам.
/// </remarks>
public sealed class UpdateDecisionCommand : BaseCommandData
{
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(UpdateDecisionCommand).GetProperty(nameof(Status)),
        typeof(UpdateDecisionCommand).GetProperty(nameof(TransferId)),
        typeof(UpdateDecisionCommand).GetProperty(nameof(Reason)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private UpdateDecisionCommand()
    {
    }

    /// <param name="status">Итог заявки.</param>
    /// <param name="transferId">Номер передачи (0 — передачи нет).</param>
    /// <param name="reason">Пояснение для человека.</param>
    public UpdateDecisionCommand(UpdateStatus status, int transferId = 0, string? reason = null)
    {
        Status = status;
        TransferId = transferId;
        Reason = reason ?? string.Empty;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.UpdateDecision;

    /// <summary>Итог заявки.</summary>
    public UpdateStatus Status { get; private set; }

    /// <summary>Номер передачи для кусков и подтверждения.</summary>
    public int TransferId { get; private set; }

    /// <summary>Пояснение для человека.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>Заявка принята, можно передавать пакет.</summary>
    public bool IsAccepted => Status == UpdateStatus.Accepted;

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    public override string ToString() => Reason.Length == 0
        ? $"заявка на обновление: {Status}"
        : $"заявка на обновление: {Status} («{Reason}»)";
}
