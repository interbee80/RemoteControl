namespace RemoteControl.Core.Metrics;

/// <summary>
/// Накопленное по одному ключу: сколько было измерений, их сумма, наибольшее значение и
/// время последнего измерения.
/// </summary>
internal sealed class MetricsAccumulator
{
    public long Count;
    public double Sum;
    public int Max;
    public DateTime LastUtc;
}
