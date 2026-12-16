using System.Security.Cryptography;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Util;

namespace RemoteControl.Client.Services;

/// <summary>
/// Отправка встроенного пакета обновления на сервер.
/// </summary>
/// <remarks>
/// Три шага, как в протоколе: заявка (<see cref="UpdateOfferCommand"/>) с версией и хешем, куски
/// (<see cref="UpdateChunkCommand"/>) по порядку, подтверждение (<see cref="UpdateCommitCommand"/>).
/// Сервер отвечает решением и итогом, здесь они превращаются в прогресс и понятный текст.
/// <para>
/// Пакет лежит в ресурсах клиента и собран из Release-сборки сервера при сборке; если пакета нет
/// (клиент собран без пайпа), обновление честно отказывается работать.
/// </para>
/// </remarks>
public sealed class ServerUpdater
{
    /// <summary>Размер куска: компромисс между накладными расходами и отзывчивостью.</summary>
    public const int ChunkBytes = 64 * 1024;

    private readonly V2ViewSession _session;
    private readonly Action<string>? _progress;

    private readonly IEmbeddedUpdatePackage _package;

    public ServerUpdater(V2ViewSession session, Action<string>? progress = null,
        IEmbeddedUpdatePackage? package = null)
    {
        _package = package ?? new EmbeddedUpdatePackage();
        _session = session;
        _progress = progress;
    }

    /// <summary>
    /// Отправляет пакет на сервер. Возвращает <c>true</c>, если сервер принял и применяет его.
    /// </summary>
    public async Task<(bool Success, string Message)> SendEmbeddedPackageAsync(
        CancellationToken cancellationToken)
    {
        if (!_package.TryGet(out var package, out var manifest) || manifest is null)
        {
            return (false, "встроенного пакета обновления нет: клиент собран без него");
        }

        if (package.Length > Core.Update.UpdatePackage.MaxPackageBytes)
        {
            return (false, $"пакет больше допустимого размера ({package.Length / 1024} КБ)");
        }

        var hash = SHA256.HashData(package);
        _progress?.Invoke($"Заявка на обновление {manifest.Version} ({package.Length / 1024} КБ)…");

        var decision = await _session.RequestUpdateDecisionAsync(package.Length, hash, manifest.Version,
            "update.zip", cancellationToken).ConfigureAwait(false);

        if (decision is null)
        {
            return (false, "сервер не ответил на заявку обновления");
        }

        if (decision.Status != UpdateStatus.Accepted)
        {
            return (false, $"сервер отказал: {decision.Status}" +
                           (decision.Reason.Length > 0 ? " — " + decision.Reason : string.Empty));
        }

        var transferId = decision.TransferId;
        var sent = 0;
        while (sent < package.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var size = Math.Min(ChunkBytes, package.Length - sent);
            await _session.SendUpdateChunkAsync(transferId, sent, package.AsMemory(sent, size),
                cancellationToken).ConfigureAwait(false);
            sent += size;
            _progress?.Invoke($"Передано {sent * 100 / package.Length}% ({sent / 1024} из " +
                              $"{package.Length / 1024} КБ)");
        }

        _progress?.Invoke("Пакет передан, сервер проверяет и применяет…");
        var result = await _session.CommitUpdateAsync(transferId, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            return (false, "сервер не ответил на подтверждение обновления");
        }

        Log.Info($"Обновление: {result.Status} {result.Version} {result.Reason}", nameof(ServerUpdater));
        return result.Status switch
        {
            UpdateStatus.Applying or UpdateStatus.Accepted =>
                (true, $"Обновление {result.Version} принято: сервер перезапускается"),
            _ => (false, $"Обновление не применено: {result.Status}" +
                         (result.Reason.Length > 0 ? " — " + result.Reason : string.Empty)),
        };
    }

    /// <summary>Версия встроенного пакета — для строки состояния до отправки.</summary>
    public string? EmbeddedVersion => _package.Version;

    /// <summary>Версия самого клиента — чтобы сравнить с установленной на сервере.</summary>
    public static string ClientVersion => BuildVersion.Current;
}
