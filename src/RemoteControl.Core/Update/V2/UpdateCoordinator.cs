using System.Security.Cryptography;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Update.V2;

/// <summary>
/// Обновление сервера как единый на всех процесс: заявка, приём кусков, проверка суммы и
/// передача пакета на применение.
/// </summary>
/// <remarks>
/// Обновление сервера — действие, которое нельзя выполнять параллельно: два оператора,
/// нажавшие «Обновить» одновременно, затирали бы друг другу файлы, а сервер перезапускался
/// бы дважды подряд. Поэтому здесь один владелец: первый, чью заявку приняли, доводит
/// передачу до конца; остальные получают <see cref="UpdateStatus.Busy"/> с указанием, кто
/// занят. Владелец ограничен и временем: если куски перестали приходить (оборвалось
/// соединение), передача освобождается и частичный файл удаляется.
/// <para>
/// Координатор не знает ни про сеть, ни про установщик: он принимает байты, проверяет их и
/// отдаёт путь к готовому пакету. Применение — дело вызывающего, а после него —
/// <see cref="Complete"/> или <see cref="Abort"/>.
/// </para>
/// </remarks>
public sealed class UpdateCoordinator : IDisposable
{
    /// <summary>Предел размера пакета обновления.</summary>
    public const int MaxPackageBytes = UpdatePackage.MaxPackageBytes;

    /// <summary>Сколько ждать следующего куска, прежде чем освободить передачу.</summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly string _stagingRoot;
    private readonly TimeSpan _idleTimeout;

    private UpdateTicket? _ticket;
    private UpdateState _state = UpdateState.Idle;
    private int _nextId;
    private bool _disposed;

    /// <param name="stagingRoot">Каталог, куда копится пакет.</param>
    /// <param name="idleTimeout">Бездействие, после которого передача освобождается.</param>
    public UpdateCoordinator(string stagingRoot, TimeSpan? idleTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingRoot);
        _stagingRoot = stagingRoot;
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
    }

    /// <summary>Текущее состояние обновления.</summary>
    public UpdateState State
    {
        get
        {
            lock (_gate)
            {
                ExpireLocked();
                return _state;
            }
        }
    }

    /// <summary>Текущая (или последняя принятая) передача.</summary>
    public UpdateTicket? Current
    {
        get
        {
            lock (_gate)
            {
                return _ticket;
            }
        }
    }

    /// <summary>Сколько обновлений доедено до применения.</summary>
    public int Completed { get; private set; }

    /// <summary>
    /// Заявка на обновление. Отказ приходит с причиной: занято другим сеансом, версия не
    /// новее установленной, пакет слишком велик.
    /// </summary>
    public UpdateStatus Offer(string ownerId, string version, int totalSize, ReadOnlySpan<byte> sha256,
        string name, string currentVersion, out UpdateTicket? ticket, out string reason)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            ExpireLocked();
            ticket = null;
            reason = string.Empty;

            switch (_state)
            {
                case UpdateState.Applying:
                    reason = "пакет уже принят и применяется: сервер перезапустится";
                    return UpdateStatus.Applying;

                case UpdateState.Uploading:
                    reason = $"обновление уже передаёт {_ticket?.OwnerId} " +
                             $"({_ticket?.Percent ?? 0}%)";
                    return UpdateStatus.Busy;
            }

            if (totalSize <= 0 || totalSize > MaxPackageBytes)
            {
                reason = $"размер пакета {totalSize} байт вне пределов 1…{MaxPackageBytes}";
                return UpdateStatus.TooLarge;
            }

            if (sha256.Length != 32)
            {
                reason = $"SHA-256 пакета должен быть 32 байта, а пришло {sha256.Length}";
                return UpdateStatus.Denied;
            }

            if (!UpdatePackage.IsNewer(version, currentVersion))
            {
                reason = $"версия {version} не новее установленной {currentVersion}";
                return UpdateStatus.NotNewer;
            }

            Directory.CreateDirectory(_stagingRoot);
            var id = ++_nextId;
            var path = Path.Combine(_stagingRoot, $"update-{id}.part");

            try
            {
                using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                stream.SetLength(0);
            }
            catch (Exception ex)
            {
                reason = "не удалось подготовить файл для пакета: " + ex.Message;
                return UpdateStatus.Failed;
            }

            _ticket = new UpdateTicket(id, ownerId, version, name ?? string.Empty, totalSize, sha256.ToArray(), path);
            _state = UpdateState.Uploading;
            ticket = _ticket;
            return UpdateStatus.Accepted;
        }
    }

    /// <summary>
    /// Принимает кусок пакета. Порядок обязателен: смещение должно совпадать с уже принятым
    /// размером — так потеря или перестановка куска видна сразу.
    /// </summary>
    public UpdateStatus AppendChunk(int transferId, int offset, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            ExpireLocked();

            if (_state != UpdateState.Uploading || _ticket is null || _ticket.Id != transferId)
            {
                return UpdateStatus.BadTransfer;
            }

            if (data.Length == 0)
            {
                return UpdateStatus.Accepted;
            }

            if (offset != _ticket.ReceivedBytes)
            {
                return UpdateStatus.WrongOffset;
            }

            if ((long)_ticket.ReceivedBytes + data.Length > _ticket.ExpectedBytes)
            {
                AbortLocked(UpdateStatus.TooLarge);
                return UpdateStatus.TooLarge;
            }

            try
            {
                using var stream = new FileStream(_ticket.StagingPath, FileMode.Append, FileAccess.Write,
                    FileShare.None);
                stream.Write(data);
            }
            catch (Exception)
            {
                AbortLocked(UpdateStatus.Failed);
                return UpdateStatus.Failed;
            }

            _ticket.ReceivedBytes += data.Length;
            _ticket.LastActivityUtc = DateTime.UtcNow;
            return UpdateStatus.Accepted;
        }
    }

    /// <summary>
    /// Подтверждение «пакет передан целиком»: проверяет, что принято ровно столько байт,
    /// сколько заявлено, и что контрольная сумма сошлась. Только после этого пакет считается
    /// готовым к применению — до подтверждения его можно бросить.
    /// </summary>
    public UpdateStatus Commit(int transferId, out UpdateTicket? completed, out string reason)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            ExpireLocked();
            completed = null;
            reason = string.Empty;

            if (_state != UpdateState.Uploading || _ticket is null || _ticket.Id != transferId)
            {
                reason = "передача неизвестна или уже завершена";
                return UpdateStatus.BadTransfer;
            }

            if (_ticket.ReceivedBytes != _ticket.ExpectedBytes)
            {
                reason = $"принято {_ticket.ReceivedBytes} из {_ticket.ExpectedBytes} байт";
                return UpdateStatus.WrongOffset;
            }

            if (!VerifyHash(_ticket, out var hashError))
            {
                AbortLocked(UpdateStatus.HashMismatch);
                reason = hashError;
                return UpdateStatus.HashMismatch;
            }

            _state = UpdateState.Applying;
            completed = _ticket;
            return UpdateStatus.Accepted;
        }
    }

    /// <summary>Обновление завершено (применено или нет): состояние освобождается.</summary>
    public void Complete()
    {
        lock (_gate)
        {
            if (_state == UpdateState.Applying)
            {
                Completed++;
            }

            FinishLocked();
        }
    }

    /// <summary>Передача прервана (клиент отказался, ошибка применения).</summary>
    public void Abort(int transferId, UpdateStatus reason)
    {
        lock (_gate)
        {
            if (_ticket is not null && _ticket.Id == transferId)
            {
                AbortLocked(reason);
            }
        }
    }

    /// <summary>
    /// Сеанс закрылся. Если он был владельцем незавершённой передачи — она освобождается,
    /// иначе сервер навсегда остался бы «занятым» половиной пакета.
    /// </summary>
    public bool ReleaseOwner(string ownerId)
    {
        lock (_gate)
        {
            if (_state != UpdateState.Uploading || _ticket is null ||
                !string.Equals(_ticket.OwnerId, ownerId, StringComparison.Ordinal))
            {
                return false;
            }

            AbortLocked(UpdateStatus.Aborted);
            return true;
        }
    }

    /// <summary>Освобождает передачу, если куски давно не приходили. Возвращает <c>true</c>, если освободил.</summary>
    public bool Expire()
    {
        lock (_gate)
        {
            return ExpireLocked();
        }
    }

    private bool ExpireLocked()
    {
        if (_state != UpdateState.Uploading || _ticket is null)
        {
            return false;
        }

        if (DateTime.UtcNow - _ticket.LastActivityUtc < _idleTimeout)
        {
            return false;
        }

        AbortLocked(UpdateStatus.Aborted);
        return true;
    }

    private bool VerifyHash(UpdateTicket ticket, out string error)
    {
        error = string.Empty;
        try
        {
            var actual = UpdatePackage.Sha256File(ticket.StagingPath);
            var expected = Convert.ToHexString(ticket.Sha256);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                error = "контрольная сумма принятого пакета не совпала с заявленной";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "не удалось проверить контрольную сумму: " + ex.Message;
            return false;
        }
    }

    private void AbortLocked(UpdateStatus reason)
    {
        _ = reason;
        FinishLocked();
    }

    private void FinishLocked()
    {
        if (_ticket is not null)
        {
            TryDelete(_ticket.StagingPath);
        }

        _ticket = null;
        _state = UpdateState.Idle;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // файл уберёт следующий запуск: это мусор, а не данные
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(UpdateCoordinator));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            FinishLocked();
        }
    }
}
