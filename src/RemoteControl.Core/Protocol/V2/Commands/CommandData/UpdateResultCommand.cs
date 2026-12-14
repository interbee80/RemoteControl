using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Итог обновления (<see cref="Enums.CommandType.UpdateResult"/>, сервер → клиент):
/// <c>[u32 номер передачи][u16 статус][строка версия][строка пояснение]</c>.
/// </summary>
/// <remarks>
/// Отправляется после подтверждения передачи: пакет проверен и принят к применению, или
/// отклонён с причиной (сумма не сошлась, файл не подготовлен). Соединение после успеха
/// закроется — сервер перезапустится.
/// </remarks>
public sealed class UpdateResultCommand : BaseCommandData
{
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(UpdateResultCommand).GetProperty(nameof(TransferId)),
        typeof(UpdateResultCommand).GetProperty(nameof(Status)),
        typeof(UpdateResultCommand).GetProperty(nameof(Version)),
        typeof(UpdateResultCommand).GetProperty(nameof(Reason)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private UpdateResultCommand()
    {
    }

    /// <param name="transferId">Номер передачи.</param>
    /// <param name="status">Итог.</param>
    /// <param name="version">Версия пакета.</param>
    /// <param name="reason">Пояснение для человека.</param>
    public UpdateResultCommand(int transferId, UpdateStatus status, string version = "", string? reason = null)
    {
        TransferId = transferId;
        Status = status;
        Version = version ?? string.Empty;
        Reason = reason ?? string.Empty;
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.UpdateResult;

    /// <summary>Номер передачи.</summary>
    public int TransferId { get; private set; }

    /// <summary>Итог.</summary>
    public UpdateStatus Status { get; private set; }

    /// <summary>Версия пакета.</summary>
    public string Version { get; private set; } = string.Empty;

    /// <summary>Пояснение для человека.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>Пакет принят и будет применён.</summary>
    public bool IsAccepted => Status is UpdateStatus.Accepted or UpdateStatus.Received;

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    public override string ToString() => Reason.Length == 0
        ? $"обновление {Version}: {Status}"
        : $"обновление {Version}: {Status} («{Reason}»)";
}
