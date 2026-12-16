using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Update.V2;
using RemoteControl.Core.Util;
using RemoteControl.Server.Update;

namespace RemoteControl.Server.V2;

/// <summary>
/// Установка пакета, принятого по сети: подготовка файлов и запуск применяющего процесса.
/// </summary>
/// <remarks>
/// Работающий exe заменить нельзя, поэтому установка разбита на две части. Здесь, в живом
/// процессе, пакет проверяется по манифесту и распаковывается (`UpdateApplier.TryStageFromFile`),
/// а затем запускается копия сервера из временного каталога с режимом <c>--apply-update</c>:
/// она дождётся остановки службы, сделает резервную копию, подменит файлы и поднимет службу
/// обратно (с откатом, если новая версия не стартовала).
/// <para>
/// Ожидание адресуется этому процессу: служба останавливает сервер экрана, тот завершается,
/// и только после этого применяющий процесс трогает файлы. Завершить себя сервер обязан сам —
/// см. вызов остановки после ответа клиенту в <see cref="V2ScreenSession"/>.
/// </para>
/// </remarks>
public sealed class ServerUpdateInstaller : IServerUpdateInstaller
{
    private readonly string _targetDirectory;
    private readonly string? _updatesDirectory;

    /// <param name="targetDirectory">Каталог программы, который обновляем; по умолчанию — свой.</param>
    /// <param name="updatesDirectory">Каталог подготовки; по умолчанию — <c>updates</c> данных сервера.</param>
    public ServerUpdateInstaller(string? targetDirectory = null, string? updatesDirectory = null)
    {
        _targetDirectory = string.IsNullOrWhiteSpace(targetDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(targetDirectory);
        _updatesDirectory = string.IsNullOrWhiteSpace(updatesDirectory) ? null : Path.GetFullPath(updatesDirectory);
    }

    /// <summary>Каталог программы, в который ставится обновление.</summary>
    public string TargetDirectory => _targetDirectory;

    public bool TryStart(UpdateTicket ticket, out string version, out string error)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        version = ticket.Version;
        error = string.Empty;

        // Манифест, версия «новее установленной», распаковка и SHA-256 каждого файла:
        // до этой проверки пакет — просто байты, которые клиент прислал.
        StagedUpdate? stagedUpdate;
        var staged = _updatesDirectory is null
            ? UpdateApplier.TryStageFromFile(ticket.StagingPath, BuildVersion.Current, out stagedUpdate, out error)
            : UpdateApplier.TryStageFromFile(ticket.StagingPath, BuildVersion.Current, _updatesDirectory,
                out stagedUpdate, out error);

        if (!staged || stagedUpdate is null)
        {
            Log.Error($"Обновление {ticket.Version} не подготовлено: {error}", nameof(ServerUpdateInstaller));
            return false;
        }

        if (!UpdateApplier.TryStartDetached(stagedUpdate, _targetDirectory, Environment.ProcessId, out error))
        {
            Log.Error($"Обновление {ticket.Version}: применяющий процесс не запущен: {error}",
                nameof(ServerUpdateInstaller));
            return false;
        }

        version = stagedUpdate.Manifest.Version;
        Log.Info($"Обновление {version} запущено: {stagedUpdate.StagingDirectory} → {_targetDirectory}, " +
                 $"жду завершения процесса {Environment.ProcessId}", nameof(ServerUpdateInstaller));
        return true;
    }
}
