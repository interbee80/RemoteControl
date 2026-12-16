using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Util;
using RemoteControl.Core.Video.V2;

namespace RemoteControl.Server.V2;

/// <summary>
/// Режим сервера экрана в сеансе пользователя: захват, ввод и передача кадров службе.
/// </summary>
/// <remarks>
/// Протокол с клиентом держит служба: она переживает смену пользователя, а этот процесс живёт
/// ровно столько, сколько существует сеанс. Здесь остаётся то, что вне сеанса невозможно, —
/// снять экран и нажать клавишу. Обмен со службой идёт теми же командами v2 по именованному каналу,
/// поэтому своего протокола у работника нет.
/// </remarks>
public static class V2WorkerMode
{
    /// <summary>Аргумент, с которым служба запускает работника.</summary>
    public const string Argument = "--session-worker";

    /// <summary>Имя канала, по которому работник подключается к службе.</summary>
    public const string PipeOption = "--pipe";

    /// <summary>Запрошен ли режим работника.</summary>
    public static bool IsRequested(string[] args) => args.Any(argument =>
        string.Equals(argument, Argument, StringComparison.OrdinalIgnoreCase));

    /// <summary>Работает до закрытия канала или отмены.</summary>
    public static int Run(string pipeName, string? dataDirectory)
    {
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            RcPaths.OverrideServerRoot(Path.GetFullPath(dataDirectory));
        }

        var (config, _) = V2ServiceConfig.LoadOrCreate();
        var logDirectory = RcPaths.ServerLogDirectory;
        Log.Configure(logDirectory, $"worker-session{Environment.ProcessId}", LogLevel.Debug,
            echoToConsole: false);

        try
        {
            return RunAsync(pipeName, config).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Error($"Работник сеанса завершился: {ex}", nameof(V2WorkerMode));
            return 1;
        }
    }

    private static async Task<int> RunAsync(string pipeName, V2ServiceConfig config)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        using var handler = new WorkerInputHandler();
        await using var link = await WorkerLink.ConnectAsync(pipeName, cts.Token).ConfigureAwait(false);

        var settings = new VideoEncoderSettings
        {
            JpegQuality = config.Quality,
            KeyFrameIntervalMs = 2000,
        };

        using var source = new ScreenVideoSource(allowSecureDesktop: config.SecureDesktop);
        using var pump = new ScreenStreamPump(link.Protocol, source, settings, config.FrameRate);

        // Ввод приходит из службы теми же командами, что клиент отправил ей.
        link.Received += (type, data) =>
        {
            switch (type)
            {
                case CommandType.MouseButton:
                    handler.MouseButton(data);
                    break;
                case CommandType.MouseMove:
                    handler.MouseMove(data);
                    break;
                case CommandType.MouseWheel:
                    handler.MouseWheel(data);
                    break;
                case CommandType.Key:
                    handler.Key(data);
                    break;
                case CommandType.SecureAttention:
                    handler.SecureAttention();
                    break;
                case CommandType.ConfigSet:
                    ApplyConfig(pump, data);
                    break;
            }
        };

        Log.Info($"Работник сеанса подключён к службе, кадров {config.FrameRate}, JPEG {config.Quality}",
            nameof(V2WorkerMode));

        await pump.RunAsync(cts.Token).ConfigureAwait(false);
        Log.Info($"Работник сеанса завершил передачу: кадров {pump.FramesSent}, " +
                 $"пропущено {pump.FramesSkipped}, событий ввода {handler.EventsInjected}",
            nameof(V2WorkerMode));
        return 0;
    }

    /// <summary>Применяет настройку канала на ходу — теми же правилами, что и служба.</summary>
    private static void ApplyConfig(ScreenStreamPump pump, byte[] data)
    {
        if (!BaseCommandData.TryDecode<ConfigSetCommand>(data, out var command, out var error) ||
            command is null)
        {
            Log.Warn($"настройка канала не разобрана: {error}", nameof(V2WorkerMode));
            return;
        }

        var config = command.Changes;
        pump.ApplySettings(new VideoEncoderSettings
        {
            JpegQuality = config.JpegQuality ?? 70,
            TileSize = config.TileSize ?? 64,
            OnlyChangedRegions = config.OnlyChangedRegions ?? true,
            KeyFrameIntervalMs = config.KeyFrameIntervalMs ?? 3000,
            ColorBits = config.ColorBits ?? 32,
        }, config.FrameRate ?? 15);
        pump.ApplyCursorSettings(config.CursorEnabled ?? true, config.CursorRate ?? 10);
        Log.Info($"Канал применён: кадров {config.FrameRate}, JPEG {config.JpegQuality}",
            nameof(V2WorkerMode));
    }
}
