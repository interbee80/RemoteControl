using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Exceptions;
using RemoteControl.Core.Metrics;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Protocol.V2.Interfaces;

namespace RemoteControl.Core.Protocol.V2.Protocols;

/// <summary>
/// Обмен с правилом входа: обёртка над любым <see cref="IProtocol"/>, которая до
/// успешного входа не пропускает ни одной посторонней команды — ни отправку, ни приём.
/// </summary>
/// <remarks>
/// Правило намеренно живёт слоем выше <see cref="CommandProtocol"/>, а не внутри него.
/// Причины:
/// <list type="bullet">
///   <item>транспорт остаётся глупым: он гоняет команды и не обязан знать, какие из них
///     существуют и в каком порядке разрешены;</item>
///   <item>правило проверяется отдельно от сети (см. самотест шлюза) и не требует
///     соединения;</item>
///   <item>когда появится разбор команд по обработчикам, он будет спрашивать состояние
///     у того же <see cref="LoginGate"/>, а не заводить своё.</item>
/// </list>
/// Шлюз ничего не проверяет сам: успешный вход подтверждает владелец — сервер после
/// проверки данных входа, клиент после получения успешного результата.
/// </remarks>
public sealed class GatedProtocol : IProtocol
{
    private readonly IProtocol _inner;
    private readonly LoginGate _gate;
    private readonly string _role;

    /// <param name="inner">Протокол обмена, поверх которого действует правило входа.</param>
    /// <param name="gate">Состояние сеанса; по умолчанию создаётся новое (без входа).</param>
    /// <param name="role">Подпись для журнала: «клиент», «сервер», имя потока.</param>
    /// <param name="sessionRole">
    /// Роль соединения: управляющее открывается входом, соединение данных — привязкой.
    /// </param>
    public GatedProtocol(IProtocol inner, LoginGate? gate = null, string role = "command",
        SessionRole sessionRole = SessionRole.Control)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _gate = gate ?? new LoginGate(sessionRole);
        _role = role;


        _inner.Recv += OnInnerRecv;
        if (_inner is CommandProtocol concrete)
        {
            concrete.Closed += OnInnerClosed;
        }
    }

    /// <summary>Состояние сеанса и правило входа.</summary>
    public LoginGate Gate => _gate;


    /// <summary>Протокол под обёрткой (доступ к счётчикам и признаку соединения).</summary>
    public IProtocol Inner => _inner;

    /// <inheritdoc />
    public event CommandReceivedHandler? Recv;

    /// <summary>
    /// Соединение завершено. <c>null</c> — штатное закрытие, иначе причина.
    /// </summary>
    public event Action<GatedProtocol, Exception?>? Closed;

    /// <inheritdoc />
    public Task Init(Stream stream, CancellationToken cancellationToken = default)
        => _inner.Init(stream, cancellationToken);

    /// <inheritdoc />
    /// <exception cref="ProtocolException">Команда запрещена в текущем состоянии сеанса.</exception>
    public Task Send(CommandType type, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (!_gate.CanSend(type))
        {
            RemoteControlMetrics.RecordCommand(type, CommandFlow.Dropped, data.Length);
            throw new ProtocolException(_gate.IsClosed
                ? $"Соединение закрыто: команда {type} не может быть отправлена."
                : $"Команда {type} запрещена до входа: сначала вход (LoginRequest/LoginResult).");
        }

        return _inner.Send(type, data, cancellationToken);
    }

    /// <summary>
    /// Учитывает результат входа, отправленный или полученный этой стороной.
    /// Возвращает <c>true</c>, если этим вызовом сеанс открыт.
    /// </summary>
    public bool ApplyLoginResult(LoginStatus status)
    {
        var opened = _gate.ApplyLoginResult(status);
        if (opened)
        {
            Log.Debug($"[{_role}] вход выполнен, сеанс открыт.", nameof(GatedProtocol));
        }

        return opened;
    }

    /// <summary>
    /// Учитывает успешную привязку потока: на соединении данных это открывает обмен так же,
    /// как вход на управляющем. Возвращает <c>true</c>, если соединение открыто этим вызовом.
    /// </summary>
    public bool ApplyBind(BindStatus status)
    {
        if (status != BindStatus.Ok)
        {
            return false;
        }

        var opened = _gate.MarkBound();
        if (opened)
        {
            Log.Debug($"[{_role}] соединение данных привязано к сеансу.", nameof(GatedProtocol));
        }

        return opened;
    }

    private void OnInnerRecv(CommandType type, byte[] data)
    {
        if (!_gate.CanReceive(type))
        {
            // До входа всё, кроме самого входа, — либо ошибка клиента, либо чужая попытка
            // воспользоваться соединением. Рвём за это соединение не будем: правило
            // соблюдается отбрасыванием, а разбираться с нарушителем — дело уровня выше.
            RemoteControlMetrics.RecordCommand(type, CommandFlow.Dropped, data.Length);
            Log.Warn($"[{_role}] команда {type} отброшена: вход не выполнен ({data.Length} байт).",
                nameof(GatedProtocol));
            return;
        }

        Recv?.Invoke(type, data);
    }

    private void OnInnerClosed(CommandProtocol sender, Exception? reason)
    {
        _gate.MarkClosed();
        try
        {
            Closed?.Invoke(this, reason);
        }
        catch (Exception ex)
        {
            Log.Warn($"[{_role}] обработчик закрытия бросил исключение: {ex.Message}", nameof(GatedProtocol));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_inner is CommandProtocol concrete)
        {
            concrete.Closed -= OnInnerClosed;
        }

        _gate.MarkClosed();
        await _inner.DisposeAsync().ConfigureAwait(false);
    }
}
