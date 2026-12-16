using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Ipc;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Protocol.V2.Interfaces;

namespace RemoteControl.Server.V2;

/// <summary>
/// Связь службы с сервером экрана в сеансе через именованный канал, теми же командами v2.
/// </summary>
/// <remarks>
/// Служба держит протокол с клиентом и не зависит от того, живёт ли сейчас процесс в сеансе:
/// выход пользователя или смена сеанса рвёт только этот канал, а соединение клиента остаётся.
/// Когда процесс сеанса подключается заново, служба продолжает передачу кадров с того места, где
/// остановилась.
/// </remarks>
public sealed class WorkerLink : IAsyncDisposable
{
    private readonly RelayCommandProtocol _protocol = new();

    private WorkerLink(RelayCommandProtocol protocol)
    {
        _ = protocol;
    }

    /// <summary>Рабочий стол, с которого идёт картинка (для строки состояния и журнала).</summary>
    public string DesktopName { get; private set; } = "нет";

    /// <summary>Протокол канала: работник пишет в него кадры так же, как писал бы клиенту.</summary>
    public Core.Protocol.V2.Interfaces.IProtocol Protocol => _protocol;

    /// <summary>Канал закрылся: процесс сеанса завершился.</summary>
    public bool IsClosed => !_protocol.IsConnected;

    /// <summary>Пришла команда от сервера экрана (кадры, курсор, состояние канала).</summary>
    public event CommandReceivedHandler? Received;

    /// <summary>Служба создаёт канал и ждёт, пока сервер экрана подключится.</summary>
    public static async Task<WorkerLink> AcceptAsync(string pipeName, CancellationToken cancellationToken)
    {
        var stream = await WorkerPipe.AcceptAsync(pipeName, cancellationToken).ConfigureAwait(false);
        var link = new WorkerLink(new RelayCommandProtocol());
        await link.AttachAsync(stream, cancellationToken).ConfigureAwait(false);
        Log.Info("Канал с сервером экрана установлен (служба ждёт первого подключения).",
            nameof(WorkerLink));
        return link;
    }

    /// <summary>Сервер экрана подключается к каналу службы.</summary>
    public static async Task<WorkerLink> ConnectAsync(string pipeName, CancellationToken cancellationToken)
    {
        var stream = await WorkerPipe.ConnectAsync(pipeName, cancellationToken).ConfigureAwait(false);
        var link = new WorkerLink(new RelayCommandProtocol());
        await link.AttachAsync(stream, cancellationToken).ConfigureAwait(false);
        Log.Info("Канал со службой установлен (сеанс подключился).", nameof(WorkerLink));
        return link;
    }

    /// <summary>Отправляет команду на другую сторону канала.</summary>
    public Task SendAsync(CommandType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        => _protocol.Send(type, payload, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _protocol.DisposeAsync().ConfigureAwait(false);
    }

    private async Task AttachAsync(Stream stream, CancellationToken cancellationToken)
    {
        // Подписка до Init: команда, пришедшая сразу после подключения, не должна потеряться.
        _protocol.Recv += OnReceived;
        await _protocol.Init(stream, cancellationToken).ConfigureAwait(false);
    }

    private void OnReceived(CommandType type, byte[] data)
    {
        if (type == CommandType.VideoScreenInfo)
        {
            // Имя рабочего стола приходит в описании экрана — держим его для журнала и строки
            // состояния: по нему видно, что показывается клиенту (обычный стол, UAC, вход).
            DesktopName = DescribeDesktop(data);
        }

        Received?.Invoke(type, data);
    }

    private static string DescribeDesktop(byte[] data)
    {
        if (!Core.Protocol.V2.Commands.CommandData.BaseCommandData
                .TryDecode<Core.Protocol.V2.Commands.CommandData.VideoScreenInfoCommand>(data, out var info,
                    out _) ||
            info is null)
        {
            return "?";
        }

        return string.IsNullOrWhiteSpace(info.DesktopName) ? info.DesktopKind.ToString() : info.DesktopName;
    }
}
