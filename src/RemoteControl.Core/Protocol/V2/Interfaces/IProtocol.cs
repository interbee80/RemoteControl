using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Interfaces;

/// <summary>
/// Обработчик принятой команды: тип и данные как есть, без разбора.
/// </summary>
/// <param name="type">Тип принятой команды.</param>
/// <param name="data">Данные команды. Массив принадлежит вызывающему и больше не используется.</param>
public delegate void CommandReceivedHandler(CommandType type, byte[] data);

/// <summary>
/// Обмен командами по сети. Реализация одинакова для клиента и для сервера: сторона
/// определяется тем, кто создал соединение, а не поведением протокола.
/// </summary>
/// <remarks>
/// Контракт намеренно маленький — три члена:
/// <list type="bullet">
/// <item><see cref="Init"/> — привязать протокол к готовому потоку и начать приём;</item>
/// <item><see cref="Send"/> — отправить одну команду;</item>
/// <item><see cref="Recv"/> — событие о принятой команде.</item>
/// </list>
/// Всё остальное (TCP, TLS, рукопожатие, разбор данных команды) — уровнем выше: протокол
/// не знает, что именно передаётся в данных, и не должен.
/// </remarks>
public interface IProtocol : IAsyncDisposable
{
    /// <summary>
    /// Привязывает протокол к готовому потоку (TCP-соединение, TLS поверх него,
    /// именованный канал) и запускает фоновый приём команд.
    /// </summary>
    /// <param name="stream">Поток, по которому идёт обмен. Владение переходит протоколу.</param>
    /// <param name="cancellationToken">Отмена инициализации.</param>
    /// <exception cref="InvalidOperationException">Протокол уже инициализирован.</exception>
    Task Init(Stream stream, CancellationToken cancellationToken = default);

    /// <summary>
    /// Отправляет одну команду. Порядок вызовов <see cref="Send"/> сохраняется: команды
    /// уходят в том порядке, в котором их отправили, даже если вызывают из разных потоков.
    /// </summary>
    /// <param name="type">Тип команды.</param>
    /// <param name="data">Данные команды; пустые допустимы.</param>
    /// <param name="cancellationToken">Отмена отправки.</param>
    Task Send(CommandType type, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    /// <summary>
    /// Принята команда. Вызывается в порядке поступления, по одной за раз, из фонового
    /// потока приёма: обработчик не должен блокировать его надолго — тяжёлую работу
    /// отправляйте в свою очередь или пул потоков.
    /// </summary>
    event CommandReceivedHandler? Recv;
}
