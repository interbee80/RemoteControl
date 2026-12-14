namespace RemoteControl.Core.Metrics;

/// <summary>Ключ накопления: инструмент и нормализованный набор тегов.</summary>
internal readonly record struct MetricsMeasurementKey(string Instrument, string Tags);
