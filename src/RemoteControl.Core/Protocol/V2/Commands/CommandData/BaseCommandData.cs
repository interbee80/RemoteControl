using System.Collections.Concurrent;
using System.Reflection;
using RemoteControl.Core.Metrics;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Базовые данные команды: тип команды, поля в порядке записи и общая механика сборки и
/// разбора данных.
/// </summary>
/// <remarks>
/// Поля объявляются один раз — <see cref="Schema"/>; запись и чтение делает база, поэтому
/// расхождению «пишем одно, читаем другое» взяться неоткуда. Ширина значения на проводе
/// определяется типом свойства:
/// <list type="bullet">
///   <item><c>byte</c>, <c>bool</c> — u8 (bool как 0/1);</item>
///   <item><c>ushort</c> — u16;</item>
///   <item><c>uint</c>, <c>int</c> (не отрицательный) — u32;</item>
///   <item><c>double</c> — f64;</item>
///   <item><c>string</c> — длина u32 и UTF-8;</item>
///   <item><c>byte[]</c> — длина u32 и данные;</item>
///   <item>перечисление — по типу своего основания.</item>
/// </list>
/// Команды, у которых раскладка зависит от содержимого (вход по трём способам, настройка
/// передачи, тайл с фиксированным заголовком), <see cref="Schema"/> не объявляют и
/// переопределяют <see cref="GenerateData"/> и <see cref="TryReadFields"/>, а в <see cref="Schema"/> возвращают
/// `null`; их разбор действительно свой.
/// </remarks>
public abstract class BaseCommandData
{
    private static readonly ConcurrentDictionary<Type, Func<BaseCommandData>> Factories = new();

    /// <summary>Тип команды, которой принадлежат эти данные — он же пойдёт в заголовок.</summary>
    public abstract CommandType CommandType { get; }

    /// <summary>
    /// Поля в порядке записи на провод. <c>null</c> — команда собирает данные сама
    /// (<see cref="GenerateData"/> и <see cref="TryReadFields"/> переопределены вручную).
    /// </summary>
    /// <remarks>
    /// Свойство абстрактное намеренно: команда без описания полей — это команда, у которой
    /// разбор молча разойдётся с записью. Компилятор заставляет объявить его явно, а
    /// «раскладка своя» пишется как <c>null</c>, а не получается по умолчанию.
    /// </remarks>
    protected abstract PropertyInfo?[]? Schema { get; }

    /// <summary>
    /// Проверка значений — одна на создание и на разбор. <c>null</c> — всё в порядке,
    /// иначе причина, по которой данные непригодны.
    /// </summary>
    protected virtual string? Validate() => null;

    /// <summary>Собирает данные команды для отправки.</summary>
    public virtual byte[] GenerateData()
    {
        var schema = Schema ?? throw new InvalidOperationException(
            $"{GetType().Name}: данные собираются вручную — переопределите GenerateData().");

        var writer = new CommandWriter();
        foreach (var property in schema)
        {
            if (property is null)
            {
                break;
            }

            CommandFieldCodec.Write(writer, property, this);
        }

        return writer.ToArray();
    }

    /// <summary>Читает данные команды из потока байт по описанию полей.</summary>
    protected virtual bool TryReadFields(ref CommandReader reader, out string? error)
    {
        error = null;

        var schema = Schema;
        if (schema is null)
        {
            error = $"{GetType().Name}: нет описания полей — переопределите TryReadFields().";
            return false;
        }

        foreach (var property in schema)
        {
            if (property is null)
            {
                break;
            }

            if (!CommandFieldCodec.TryRead(ref reader, property, this, out error))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Разбирает данные команды в новый экземпляр: создаёт его, читает поля по описанию,
    /// игнорирует хвост (расширение новой версией) и проверяет значения.
    /// </summary>
    public static bool TryDecode<T>(ReadOnlySpan<byte> data, out T? command, out string? error)
        where T : BaseCommandData
    {
        command = null;
        error = null;

        var factory = Factories.GetOrAdd(typeof(T), static type => CreateFactory(type));
        BaseCommandData instance;
        try
        {
            instance = factory();
        }
        catch (Exception ex)
        {
            error = $"не удалось создать {typeof(T).Name}: {ex.Message}";
            RemoteControlMetrics.RecordCommand(CommandType.Unknown, CommandFlow.Failed, data.Length);
            return false;
        }

        var reader = new CommandReader(data);
        if (!instance.TryReadFields(ref reader, out error))
        {
            RemoteControlMetrics.RecordCommand(instance.CommandType, CommandFlow.Failed, data.Length);
            return false;
        }

        // Хвост после известных полей — расширение новой версией, а не ошибка.
        reader.SkipRemaining();

        if ((error = instance.Validate()) is not null)
        {
            RemoteControlMetrics.RecordCommand(instance.CommandType, CommandFlow.Failed, data.Length);
            return false;
        }

        command = (T)instance;
        return true;
    }

    /// <summary>Проверяет значения и бросает исключение из конструктора, если данные непригодны.</summary>
    protected void ThrowIfInvalid()
    {
        if (Validate() is { } error)
        {
            throw new ArgumentException(error, GetType().Name);
        }
    }

    private static Func<BaseCommandData> CreateFactory(Type type)
    {
        foreach (var constructor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (constructor.GetParameters().Length != 0)
            {
                continue;
            }

            return () => (BaseCommandData)constructor.Invoke(null);
        }

        throw new InvalidOperationException(
            $"{type.Name}: для разбора нужен конструктор без параметров (можно закрытый).");
    }
}
