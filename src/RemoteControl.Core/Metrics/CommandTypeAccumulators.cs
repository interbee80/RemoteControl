namespace RemoteControl.Core.Metrics;

/// <summary>
/// Накопление метрик одного типа команды по судьбам: отправлена, принята, отброшена,
/// не разобрана (индексы совпадают с <c>CommandFlow</c>).
/// </summary>
internal sealed class CommandTypeAccumulators
{
    public readonly long[] Commands = new long[4];
    public readonly long[] Bytes = new long[4];
    public readonly DateTime?[] LastUtc = new DateTime?[4];
    public int MaxBytes;
}
