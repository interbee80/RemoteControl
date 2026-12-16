using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Заявка на обновление сервера (<see cref="Enums.CommandType.UpdateOffer"/>, клиент → сервер).
/// Данные: <c>[u32 размер][32 байта SHA-256][строка версия][строка имя пакета]</c>.
/// </summary>
/// <remarks>
/// Отправляется на управляющем соединении до передачи файла: сервер должен успеть отказать —
/// версия не новее, пакет велик, обновление уже идёт. Сам файл едет кусками по соединению
/// данных <c>Files</c>, а не этой командой: пакет крупнее предела команды.
/// </remarks>
public sealed class UpdateOfferCommand : BaseCommandData
{
    /// <summary>Размер хэша SHA-256 в байтах.</summary>
    public const int Sha256Bytes = 32;

    private static readonly PropertyInfo?[] Fields =
    [
        typeof(UpdateOfferCommand).GetProperty(nameof(TotalSize)),
        typeof(UpdateOfferCommand).GetProperty(nameof(Sha256)),
        typeof(UpdateOfferCommand).GetProperty(nameof(Version)),
        typeof(UpdateOfferCommand).GetProperty(nameof(Name)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private UpdateOfferCommand()
    {
    }

    /// <param name="totalSize">Полный размер пакета в байтах.</param>
    /// <param name="sha256">SHA-256 пакета (32 байта) — по нему проверяется приём.</param>
    /// <param name="version">Версия пакета.</param>
    /// <param name="name">Имя файла пакета — только для журнала и интерфейса.</param>
    public UpdateOfferCommand(int totalSize, ReadOnlySpan<byte> sha256, string version, string? name = null)
    {
        TotalSize = totalSize;
        Sha256 = sha256.ToArray();
        Version = version ?? string.Empty;
        Name = name ?? string.Empty;
        ThrowIfInvalid();
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.UpdateOffer;

    /// <summary>Полный размер пакета.</summary>
    public int TotalSize { get; private set; }

    /// <summary>SHA-256 пакета.</summary>
    public byte[] Sha256 { get; private set; } = [];

    /// <summary>Версия пакета.</summary>
    public string Version { get; private set; } = string.Empty;

    /// <summary>Имя файла пакета.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    /// <inheritdoc />
    protected override string? Validate()
    {
        if (TotalSize <= 0)
        {
            return "размер пакета должен быть положительным";
        }

        if (Sha256.Length != Sha256Bytes)
        {
            return $"SHA-256 пакета должен быть {Sha256Bytes} байт, а пришло {Sha256.Length}";
        }

        return Version.Length == 0 ? "версия пакета не указана" : null;
    }

    public override string ToString()
        => $"заявка на обновление: {Version}, {TotalSize / 1024} КБ" +
           (Name.Length == 0 ? string.Empty : $", «{Name}»");
}
