using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RemoteControl.Core.Ipc;

/// <summary>
/// Именованный канал между службой и сервером экрана в сеансе пользователя.
/// </summary>
/// <remarks>
/// Служба создаёт канал и ждёт подключения; процесс в сеансе подключается к нему и говорит по
/// нему теми же командами v2, что уходят клиенту (см. RelayCommandProtocol). Своего формата у
/// канала нет намеренно: два описания обмена разошлись бы при первой же правке протокола.
/// <para>
/// Имя содержит случайный идентификатор и передаётся процессу сеанса в командной строке, поэтому
/// подключиться может только процесс, запущенный самой службой. Права: полный доступ у SYSTEM,
/// «Администраторов» и текущего пользователя (для портативного режима и самотестов).
/// </para>
/// </remarks>
public static class WorkerPipe
{
    /// <summary>Префикс имени канала.</summary>
    public const string Prefix = "RemoteControl.Worker.";

    /// <summary>Новое уникальное имя канала.</summary>
    public static string NewName() => Prefix + Guid.NewGuid().ToString("N");

    /// <summary>Служба создаёт канал и ждёт подключения сервера экрана.</summary>
    public static async Task<Stream> AcceptAsync(string pipeName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        var server = CreateServer(pipeName);
        try
        {
            await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Сервер экрана подключается к каналу, созданному службой.</summary>
    public static async Task<Stream> ConnectAsync(string pipeName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough, TokenImpersonationLevel.Identification);
        try
        {
            await client.ConnectAsync(30000, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static NamedPipeServerStream CreateServer(string pipeName)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        try
        {
            using var current = WindowsIdentity.GetCurrent();
            if (current.User is not null)
            {
                security.AddAccessRule(new PipeAccessRule(current.User, PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }
        }
        catch
        {
            // Останется доступ только у SYSTEM и «Администраторов».
        }

        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            0, 0, security);
    }
}
