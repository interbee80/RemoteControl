using RemoteControl.Core.Update.V2;
using RemoteControl.Server.V2;

namespace RemoteControl.Server;

/// <summary>
/// Подставной установщик для самотеста: настоящий останавливает службу, подменяет файлы
/// программы и перезапускает её — на машине разработчика это недопустимо.
/// </summary>
/// <remarks>
/// Проверяется именно стык «подтверждение передачи → запуск установки»: сколько раз его
/// позвали, с каким пакетом, и освобождается ли передача, когда установщик отказывает.
/// </remarks>
internal sealed class SelfTestUpdateInstaller : IServerUpdateInstaller
{
    /// <summary>Сколько раз установку запускали.</summary>
    public int Calls { get; private set; }

    /// <summary>Пакет, который пришёл в последний раз.</summary>
    public UpdateTicket? LastTicket { get; private set; }

    /// <summary>Отказывать вместо установки.</summary>
    public bool Refuse { get; set; }

    public bool TryStart(UpdateTicket ticket, out string version, out string error)
    {
        Calls++;
        LastTicket = ticket;
        version = ticket.Version;

        if (Refuse)
        {
            error = "самотест: установщик отказал";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
