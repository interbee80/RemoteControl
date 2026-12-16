using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Ipc;

/// <summary>
/// Канал между службой и сервером экрана в сеансе пользователя (именованный канал Windows).
/// </summary>
/// <remarks>
/// Протокол связи держит служба: она слушает порт и ведёт обмен с клиентом. Картинку и ввод
/// умеет только процесс в интерактивном сеансе, поэтому он подключается к службе и передаёт ей
/// готовые команды протокола — те же самые <see cref="CommandType"/>, что уходят клиенту.
/// <para>
/// Канал не вводит своего протокола: он переносит полезную нагрузку команд как есть. Так у
/// службы и сеанса нет двух разных описаний обмена, а картинка и ввод не дублируются.
/// </para>
/// <para>
/// Имя канала содержит случайный идентификатор и передаётся процессу сеанса в командной строке,
/// поэтому подключиться может только тот процесс, который запустила сама служба. Права: полный
/// доступ у SYSTEM и «Администраторов» — больше никому канал не нужен.
/// </para>
/// </remarks>
public sealed class WorkerChannel : IDisposable
{
    /// <summary>Максимальный размер полезной нагрузки одного сообщения (кадр с тайлами бывает крупным).</summary>
    public const int MaxPayloadBytes = 8 * 1024 * 1024;

    /// <summary>Префикс имени канала: по нему служба и сеанс находят друг друга.</summary>
    public const string PipePrefix = "RemoteControl.Worker.";

    private readonly Stream _stream;
    private readonly byte[] _header = new byte[5];
    private readonly object _writeGate = new();

    private WorkerChannel(Stream stream)
    {
        _stream = stream;
    }

    /// <summary>Канал закрыт: сеанс завершился или служба остановилась.</summary>
    public bool IsClosed { get; private set; }

    /// <summary>
    /// Служба создаёт канал и ждёт подключения сервера экрана.
    /// </summary>
    /// <param name="pipeName">Имя канала (без префикса): служба передаёт его в командной строке.</param>
    /// <param name="cancellationToken">Отмена ожидания.</param>
    public static async Task<WorkerChannel> AcceptAsync(string pipeName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);

        var server = CreateServer(pipeName);
        try
        {
            await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new WorkerChannel(server);
    }

    /// <summary>Сервер экрана в сеансе подключается к каналу, созданному службой.</summary>
    public static async Task<WorkerChannel> ConnectAsync(string pipeName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);

        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough, TokenImpersonationLevel.Identification);
        try
        {
            await client.ConnectAsync(30000, cancellationToken).ConfigureAwait(false);
            return new WorkerChannel(client);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Отправляет команду протокола в канал.</summary>
    public async Task SendAsync(CommandType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length > MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payload),
                $"полезная нагрузка {payload.Length} байт больше предела {MaxPayloadBytes}");
        }

        var frame = new byte[5 + payload.Length];
        frame[0] = (byte)type;
        BitConverter.TryWriteBytes(frame.AsSpan(1), payload.Length);
        payload.CopyTo(frame.AsMemory(5));

        // Отправки сериализуются: канал один, и половинчатых сообщений в нём быть не должно.
        var gate = _writeGate;
        lock (gate)
        {
            _stream.Write(frame);
            _stream.Flush();
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// Читает следующую команду. Возвращает <c>null</c>, если канал закрылся.
    /// </summary>
    public async Task<(CommandType Type, byte[] Payload)?> ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            var headerRead = await ReadExactlyAsync(_header, cancellationToken).ConfigureAwait(false);
            if (!headerRead)
            {
                IsClosed = true;
                return null;
            }

            var type = (CommandType)_header[0];
            var length = BitConverter.ToInt32(_header, 1);
            if (length < 0 || length > MaxPayloadBytes)
            {
                throw new InvalidDataException($"недопустимый размер сообщения: {length}");
            }

            var payload = new byte[length];
            if (length > 0 && !await ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false))
            {
                IsClosed = true;
                return null;
            }

            return (type, payload);
        }
        catch (EndOfStreamException)
        {
            IsClosed = true;
            return null;
        }
        catch (IOException)
        {
            IsClosed = true;
            return null;
        }
    }

    private async Task<bool> ReadExactlyAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await _stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    /// <summary>
    /// Сервер канала с правами: полный доступ только SYSTEM и «Администраторам». Имя содержит
    /// случайный идентификатор, поэтому посторонний процесс к каналу не подключится.
    /// </summary>
    private static NamedPipeServerStream CreateServer(string pipeName)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        // Текущий пользователь — для портативного режима и самотестов, где служба не участвует:
        // без этого правила создать канал из-под обычной учётной записи нельзя.
        try
        {
            using var current = WindowsIdentity.GetCurrent();
            if (current.User is not null)
            {
                security.AddAccessRule(new PipeAccessRule(current.User,
                    PipeAccessRights.FullControl, AccessControlType.Allow));
            }
        }
        catch
        {
            // Не удалось — канал останется доступен SYSTEM и «Администраторам».
        }

        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            0, 0, security);
    }

    /// <summary>Новое уникальное имя канала — служба передаёт его серверу экрана в аргументах.</summary>
    public static string NewPipeName() => PipePrefix + Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        IsClosed = true;
        _stream.Dispose();
    }
}
