namespace RemoteControl.Core.Update.V2;

/// <summary>
/// Принятая заявка на обновление: чья она, какой версии и сколько уже принято.
/// </summary>
/// <remarks>
/// Заявка живёт столько же, сколько передача. Владелец заявки — тот сеанс, который её подал:
/// только он может досылать куски и подтверждать, а его отключение освобождает обновление,
/// чтобы сервер не остался с половиной пакета и вечным «занято».
/// </remarks>
public sealed class UpdateTicket
{
    internal UpdateTicket(int id, string ownerId, string version, string name, int expectedBytes,
        byte[] sha256, string stagingPath)
    {
        Id = id;
        OwnerId = ownerId;
        Version = version;
        Name = name;
        ExpectedBytes = expectedBytes;
        Sha256 = sha256;
        StagingPath = stagingPath;
        LastActivityUtc = DateTime.UtcNow;
    }

    /// <summary>Номер передачи — им помечаются куски и подтверждение.</summary>
    public int Id { get; }

    /// <summary>Сеанс, который подал заявку.</summary>
    public string OwnerId { get; }

    /// <summary>Версия пакета.</summary>
    public string Version { get; }

    /// <summary>Имя файла пакета (для журнала и интерфейса).</summary>
    public string Name { get; }

    /// <summary>Сколько байт должно быть принято.</summary>
    public int ExpectedBytes { get; }

    /// <summary>Заявленная контрольная сумма пакета.</summary>
    public byte[] Sha256 { get; }

    /// <summary>Файл, в который копится пакет.</summary>
    public string StagingPath { get; }

    /// <summary>Сколько байт уже принято.</summary>
    public int ReceivedBytes { get; internal set; }

    /// <summary>Когда последний раз приходил кусок (для освобождения по бездействию).</summary>
    public DateTime LastActivityUtc { get; internal set; }

    /// <summary>Сколько процентов пакета принято.</summary>
    public int Percent => ExpectedBytes <= 0 ? 0 : (int)(ReceivedBytes * 100L / ExpectedBytes);

    public override string ToString()
        => $"передача {Id}: {Version}, {ReceivedBytes}/{ExpectedBytes} байт ({Percent}%), сеанс {OwnerId}";
}
