using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Protocol.V2.Interfaces;
using RemoteControl.Core.Protocol.V2.Protocols;

namespace RemoteControl.Server.V2;

/// <summary>
/// Текущий канал к серверу экрана в сеансе — общая точка для всех сеансов клиентов.
/// </summary>
/// <remarks>
/// Работник в сеансе — сменная деталь: пользователь может выйти, сеанс — смениться, процесс —
/// упасть. Сеансы клиентов живут в службе и переживают это: они подписываются на события хаба и
/// при подключении нового работника продолжают передачу кадров, ничего не разрывая.
/// <para>
/// Команды по каналу идут как есть, без перевода: хаб только передаёт их в нужную сторону.
/// </para>
/// </remarks>
public sealed class WorkerLinkHub : IAsyncDisposable
{
    private readonly object _gate = new();
    private WorkerLink? _current;

    /// <summary>Канал подключился (<c>null</c> — отключился).</summary>
    public event Action<WorkerLink?>? LinkChanged;

    /// <summary>Пришла команда от работника: кадры, курсор, состояние канала.</summary>
    public event CommandReceivedHandler? Received;

    /// <summary>Подключён ли работник.</summary>
    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return _current is { IsClosed: false };
            }
        }
    }

    /// <summary>Имя рабочего стола, с которого работник отдаёт картинку.</summary>
    public string DesktopName
    {
        get
        {
            lock (_gate)
            {
                return _current?.DesktopName ?? "нет";
            }
        }
    }

    /// <summary>Ставит новый канал и снимает прежний.</summary>
    public async Task AttachAsync(WorkerLink link)
    {
        ArgumentNullException.ThrowIfNull(link);

        WorkerLink? previous;
        lock (_gate)
        {
            previous = _current;
            _current = link;
        }

        if (previous is not null)
        {
            previous.Received -= OnReceived;
            await previous.DisposeAsync().ConfigureAwait(false);
        }

        link.Received += OnReceived;
        Log.Info("Канал к серверу экрана подключён — сеансы продолжают передачу.", nameof(WorkerLinkHub));
        LinkChanged?.Invoke(link);
    }

    /// <summary>Отправляет команду работнику. Возвращает <c>false</c>, если канала нет.</summary>
    public async Task<bool> SendAsync(CommandType type, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        WorkerLink? link;
        lock (_gate)
        {
            link = _current;
        }

        if (link is null || link.IsClosed)
        {
            return false;
        }

        try
        {
            await link.SendAsync(type, payload, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Канал к серверу экрана: отправка {type} не удалась: {ex.Message}", nameof(WorkerLinkHub));
            return false;
        }
    }

    private void OnReceived(CommandType type, byte[] data) => Received?.Invoke(type, data);

    public async ValueTask DisposeAsync()
    {
        WorkerLink? link;
        lock (_gate)
        {
            link = _current;
            _current = null;
        }

        if (link is not null)
        {
            link.Received -= OnReceived;
            await link.DisposeAsync().ConfigureAwait(false);
        }
    }
}
