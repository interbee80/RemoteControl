using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Input;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Video;
using RemoteControl.Core.Win32;

namespace RemoteControl.Server.V2;

/// <summary>
/// Обработка команд ввода в процессе сеанса: декодирование и внедрение.
/// </summary>
/// <remarks>
/// Живёт в сеансе, потому что только здесь работает <c>SendInput</c> и доступен рабочий стол.
/// Служба эти команды не разбирает — она пересылает их по каналу как есть, поэтому поля и
/// раскладка описаны ровно в одном месте (в самих командах v2).
/// </remarks>
public sealed class WorkerInputHandler : IDisposable
{
    private readonly InputInjector _injector = new();

    /// <summary>Сколько событий внедрено — для журнала.</summary>
    public long EventsInjected => _injector.EventsInjected;

    /// <summary>Каким путём доставлен последний пакет (SendInput, сообщения окна, нет).</summary>
    public string LastPath => _injector.LastPath;

    /// <summary>Нажатие или отпускание кнопки мыши.</summary>
    public void MouseButton(byte[] data)
    {
        if (!BaseCommandData.TryDecode<MouseButtonCommand>(data, out var command, out var error) ||
            command is null)
        {
            Log.Warn($"кнопка мыши не разобрана: {error}", nameof(WorkerInputHandler));
            return;
        }

        Inject([InputRecord.MouseButton((int)command.Button, command.Action == MouseButtonAction.Down,
            command.X, command.Y, Environment.TickCount)], $"кнопка {command.Button} {command.Action}");
    }

    /// <summary>Перемещение указателя.</summary>
    public void MouseMove(byte[] data)
    {
        if (!BaseCommandData.TryDecode<MouseMoveCommand>(data, out var command, out var error) || command is null)
        {
            Log.Warn($"перемещение мыши не разобрано: {error}", nameof(WorkerInputHandler));
            return;
        }

        Inject([InputRecord.MouseMove(command.X, command.Y, Environment.TickCount)], "курсор");
    }

    /// <summary>Прокрутка колеса.</summary>
    public void MouseWheel(byte[] data)
    {
        if (!BaseCommandData.TryDecode<MouseWheelCommand>(data, out var command, out var error) ||
            command is null)
        {
            Log.Warn($"колесо не разобрано: {error}", nameof(WorkerInputHandler));
            return;
        }

        Inject([InputRecord.MouseWheel((short)command.Delta, horizontal: false, command.X, command.Y,
            Environment.TickCount)], "колесо");
    }

    /// <summary>Нажатие или отпускание клавиши.</summary>
    public void Key(byte[] data)
    {
        if (!BaseCommandData.TryDecode<KeyCommand>(data, out var command, out var error) || command is null)
        {
            Log.Warn($"клавиша не разобрана: {error}", nameof(WorkerInputHandler));
            return;
        }

        var down = command.Action == KeyAction.Down;
        var record = InputRecord.Key(down ? InputKind.KeyDown : InputKind.KeyUp, command.VirtualKey,
            command.ScanCode, command.Extended, command.System, Environment.TickCount, command.TextChar);
        var description = $"клавиша vk=0x{command.VirtualKey:X2} scan=0x{command.ScanCode:X2} {command.Action}";
        if (record.TextChar > 0)
        {
            description += $" символ «{(char)record.TextChar}»";
        }

        Inject([record], description);
    }

    /// <summary>Ctrl+Alt+Del: только через SendSAS.</summary>
    public void SecureAttention()
    {
        if (!_injector.SendSecureAttention(out var error))
        {
            Log.Warn($"защищённое внимание не отправлено: {error}", nameof(WorkerInputHandler));
        }
    }

    private void Inject(IReadOnlyList<InputRecord> records, string description)
    {
        var info = ScreenInfoProvider.Query(captureAllMonitors: true);
        var sourceRect = ScreenInfoProvider.CaptureRectangle(info);
        if (_injector.Inject([..records], sourceRect, out var error))
        {
            Log.Info($"ИНЖЕКТ {description}: доставлено путём «{_injector.LastPath}»",
                nameof(WorkerInputHandler));
            return;
        }

        Log.Warn($"ИНЖЕКТ {description}: не доставлено ({_injector.LastPath}): {error}",
            nameof(WorkerInputHandler));
    }

    public void Dispose()
    {
        // Инжектор не хранит внешних ресурсов: поток внедрения завершится вместе с процессом.
    }
}
