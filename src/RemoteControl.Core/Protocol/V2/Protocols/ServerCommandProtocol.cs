using System.Net.Sockets;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Protocols;

/// <summary>
/// Протокол сервера: пока сеанс не авторизован, пропускаются только вход, привязка и
/// служебные команды; после авторизации — набор, положенный роли соединения.
/// </summary>
/// <remarks>
/// Правило живёт здесь, а не в обработчиках сеанса, потому что раньше проверка стояла
/// в четырёх местах из шестнадцати, и в остальных её просто забыли — до авторизации
/// проходили движение мыши, нажатия клавиш и защищённое внимание. Одна таблица на оба
/// направления (приём и отправку) убирает эту возможность.
/// <para>
/// Авторизацию подтверждает владелец сеанса после проверки данных: сервер вызывает
/// <see cref="AuthorizeControl"/> после успешного входа и <see cref="AuthorizeData"/> после
/// успешной привязки потока. Сам протокол пароль не проверяет и токенов не знает.
/// </para>
/// </remarks>
public sealed class ServerCommandProtocol : CommandProtocol
{
    /// <summary>Состояние «авторизации ещё нет».</summary>
    private const int AnonymousRole = -1;

    /// <summary>Управляющее соединение авторизовано входом.</summary>
    private const int ControlRole = 0;

    /// <summary>Соединение данных авторизовано привязкой.</summary>
    private const int DataRole = 1;

    private int _role = AnonymousRole;
    private DataStreamKind _streamKind = DataStreamKind.Unknown;

    /// <summary>Принимает соединение и запускает обмен (сторона сервера).</summary>
    public static Task<ServerCommandProtocol> AcceptAsync(TcpListener listener,
        CancellationToken cancellationToken = default)
        => AcceptCoreAsync<ServerCommandProtocol>(listener, cancellationToken);

    /// <summary>Подключается к серверу: нужно самотесту и другим серверам сервера.</summary>
    public static Task<ServerCommandProtocol> ConnectAsync(string host, int port,
        CancellationToken cancellationToken = default)
        => ConnectCoreAsync<ServerCommandProtocol>(host, port, cancellationToken);

    /// <summary>Сеанс авторизован — входом или привязкой.</summary>
    public bool IsAuthorized => Volatile.Read(ref _role) != AnonymousRole;

    /// <summary>Роль соединения или <c>null</c>, пока авторизации нет.</summary>
    public SessionRole? Role => Volatile.Read(ref _role) switch
    {
        ControlRole => SessionRole.Control,
        DataRole => SessionRole.Data,
        _ => null,
    };

    /// <summary>Вид привязанного потока (имеет смысл только для роли <see cref="SessionRole.Data"/>).</summary>
    public DataStreamKind StreamKind => _streamKind;

    /// <summary>Вход выполнен: открыт набор команд управляющего соединения.</summary>
    public bool AuthorizeControl() => Open(ControlRole);

    /// <summary>Поток привязан: открыт набор команд этого потока.</summary>
    public bool AuthorizeData(DataStreamKind kind)
    {
        if (kind == DataStreamKind.Unknown)
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "Привязка без вида потока не авторизует соединение.");
        }

        _streamKind = kind;
        return Open(DataRole);
    }

    /// <inheritdoc />
    protected override string PolicyState => Role switch
    {
        SessionRole.Control => "управляющее соединение: команда не входит в его набор",
        SessionRole.Data => $"поток {_streamKind}: команда не входит в его набор",
        _ => "вход не выполнен",
    };

    /// <inheritdoc />
    protected override bool IsAllowed(CommandType type, CommandFlow flow)
    {
        // Служебные команды разрешены всегда: базовый класс отвечает на пинг сам, а Bye
        // закрывает соединение. Иначе проверка живучести зависела бы от состояния сеанса.
        if (type is CommandType.Ping or CommandType.Pong or CommandType.Bye)
        {
            return true;
        }

        return Role switch
        {
            null => BeforeAuthorization(type, flow),
            SessionRole.Control => OnControl(type, flow),
            SessionRole.Data => OnData(type, flow),
            _ => false,
        };
    }

    /// <summary>До авторизации: только то, что её и выполняет.</summary>
    private static bool BeforeAuthorization(CommandType type, CommandFlow flow)
        => flow == CommandFlow.Received
            ? type is CommandType.LoginRequest or CommandType.Bind
            : type is CommandType.LoginResult or CommandType.BindOk;

    /// <summary>Управляющее соединение: вход, ввод, настройка, команды сеанса и обновление.</summary>
    private static bool OnControl(CommandType type, CommandFlow flow)
        => flow == CommandFlow.Received
            ? type is CommandType.MouseMove
                or CommandType.MouseButton
                or CommandType.MouseWheel
                or CommandType.Key
                or CommandType.SecureAttention
                or CommandType.ConfigSet
                or CommandType.UpdateOffer
                or CommandType.UpdateChunk
                or CommandType.UpdateCommit
            : type is CommandType.ConfigState
                or CommandType.UpdateDecision
                or CommandType.UpdateResult;

    /// <summary>Соединение данных: только команды своего потока.</summary>
    private bool OnData(CommandType type, CommandFlow flow) => _streamKind switch
    {
        DataStreamKind.Video => flow == CommandFlow.Received
            ? type is CommandType.VideoKeyframeRequest
            : type is CommandType.VideoScreenInfo
                or CommandType.VideoFrameBegin
                or CommandType.VideoFrameTile
                or CommandType.VideoCursorUpdate
                or CommandType.VideoCursorShape,

        // Поток ввода и файлов пока не открывается сервером (привязка принимает только видео),
        // но набор команд для них уже описан: когда потоки появятся, менять здесь нечего.
        DataStreamKind.Input => flow == CommandFlow.Received &&
                                type is CommandType.MouseMove
                                    or CommandType.MouseButton
                                    or CommandType.MouseWheel
                                    or CommandType.Key
                                    or CommandType.SecureAttention,

        DataStreamKind.Files => flow == CommandFlow.Received &&
                                type is CommandType.UpdateChunk or CommandType.UpdateCommit,

        _ => false,
    };

    private bool Open(int role) => Interlocked.CompareExchange(ref _role, role, AnonymousRole) == AnonymousRole;
}
