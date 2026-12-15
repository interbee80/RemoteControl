using RemoteControl.Core.Protocol.V2.Enums;
using System.Reflection;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Запрос защищённого внимания — то же, что Ctrl+Alt+Del на самой машине.
/// </summary>
/// <remarks>
/// Отдельная команда, а не пара нажатий: Ctrl+Alt+Del система не отдаёт симулированному
/// вводу, её обрабатывает только <c>SendSAS</c>, и для неё нужны права (служба или политика
/// «разрешить приложениям отправлять безопасное внимание»). Данных у команды нет.
/// </remarks>
public sealed class SecureAttentionCommand : BaseCommandData
{
    public override CommandType CommandType => CommandType.SecureAttention;

    /// <summary>Полей нет: команда без данных.</summary>
    protected override PropertyInfo?[]? Schema => [];

    public override string ToString() => "Защищённое внимание";
}
