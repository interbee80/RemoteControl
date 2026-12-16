using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Util;
using System.Reflection;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Ответ на пинг: заодно сообщает версию сервера.
/// </summary>
/// <remarks>
/// Пинг идёт постоянно (клиент присылает его раз в 10 секунд), поэтому версия сервера — удобный
/// «пассажир»: клиент узнаёт, что на том конце за версия, без отдельной команды и без повторного
/// входа. Версия нужна интерфейсу — показать в списке подключений и понять, не пора ли предлагать
/// обновление.
/// </remarks>
public sealed class PongCommand : BaseCommandData
{
    public PongCommand()
    {
    }

    public PongCommand(string serverVersion)
    {
        ServerVersion = serverVersion;
    }

    /// <summary>Версия сервера, ответившего на пинг (например, «2.1.31»).</summary>
    public string ServerVersion { get; set; } = BuildVersion.Current;

    public override CommandType CommandType => CommandType.Pong;

    /// <summary>Поля в порядке записи.</summary>
    private static readonly PropertyInfo?[] Fields =
    [
        typeof(PongCommand).GetProperty(nameof(ServerVersion)),
    ];

    protected override PropertyInfo?[]? Schema => Fields;

    public override string ToString() => $"Понг (сервер {ServerVersion})";
}
