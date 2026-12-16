namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>Какой рабочий стол Windows сейчас захватывается.</summary>
public enum DesktopKind : ushort
{
    /// <summary>Обычный рабочий стол вошедшего пользователя.</summary>
    Default = 0,

    /// <summary>Защищённый рабочий стол UAC (запрос подтверждения).</summary>
    SecureUac = 1,

    /// <summary>Экран входа в систему (LogonUI).</summary>
    LogonScreen = 2,
}
