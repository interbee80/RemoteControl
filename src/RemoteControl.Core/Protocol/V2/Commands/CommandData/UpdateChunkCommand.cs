using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Кусок пакета обновления (<see cref="Enums.CommandType.UpdateChunk"/>, клиент → сервер,
/// по соединению данных <c>Files</c>): <c>[u32 номер передачи][u32 смещение][u32 длина][данные]</c>.
/// </summary>
/// <remarks>
/// Пакет едет кусками, потому что может быть крупнее предела одной команды (и держать его
/// целиком в памяти незачем). Смещение обязательно: сервер принимает только ожидаемое —
/// так потерянный или переставленный кусок виден сразу, а не выясняется битым архивом.
/// </remarks>
public sealed class UpdateChunkCommand : BaseCommandData
{
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(UpdateChunkCommand).GetProperty(nameof(TransferId)),
        typeof(UpdateChunkCommand).GetProperty(nameof(Offset)),
        typeof(UpdateChunkCommand).GetProperty(nameof(Data)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private UpdateChunkCommand()
    {
    }

    /// <param name="transferId">Номер передачи из решения сервера.</param>
    /// <param name="offset">Смещение куска в пакете.</param>
    /// <param name="data">Байты куска.</param>
    public UpdateChunkCommand(int transferId, int offset, ReadOnlyMemory<byte> data)
    {
        TransferId = transferId;
        Offset = offset;
        Data = data.ToArray();
        ThrowIfInvalid();
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.UpdateChunk;

    /// <summary>Номер передачи.</summary>
    public int TransferId { get; private set; }

    /// <summary>Смещение куска в пакете.</summary>
    public int Offset { get; private set; }

    /// <summary>Байты куска.</summary>
    public byte[] Data { get; private set; } = [];

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    /// <inheritdoc />
    protected override string? Validate()
    {
        if (TransferId <= 0)
        {
            return "номер передачи не указан";
        }

        return Offset < 0 ? "смещение куска не может быть отрицательным" : null;
    }

    public override string ToString()
        => $"кусок передачи {TransferId}: смещение {Offset}, {Data.Length} байт";
}
