using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Пакет обновления передан целиком (<see cref="Enums.CommandType.UpdateCommit"/>,
/// клиент → сервер): <c>[u32 номер передачи]</c>.
/// </summary>
/// <remarks>
/// Отдельная команда нужна, потому что «последний кусок» ≠ «передай на применение»: до
/// подтверждения сервер только копит файл, и клиент может отказаться, оборвав передачу.
/// Только после этой команды сервер проверяет сумму целиком и запускает обновление.
/// </remarks>
public sealed class UpdateCommitCommand : BaseCommandData
{
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(UpdateCommitCommand).GetProperty(nameof(TransferId)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private UpdateCommitCommand()
    {
    }

    /// <param name="transferId">Номер передачи из решения сервера.</param>
    public UpdateCommitCommand(int transferId)
    {
        TransferId = transferId;
        ThrowIfInvalid();
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.UpdateCommit;

    /// <summary>Номер передачи.</summary>
    public int TransferId { get; private set; }

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    /// <inheritdoc />
    protected override string? Validate()
        => TransferId <= 0 ? "номер передачи не указан" : null;

    public override string ToString() => $"подтверждение передачи {TransferId}";
}
