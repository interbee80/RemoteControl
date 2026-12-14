using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.Login;

/// <summary>
/// Вход по статическому паролю сервера (задаётся при установке, хранится как PBKDF2-хеш).
/// </summary>
/// <param name="Password">Пароль в открытом виде — он и передаётся по TLS-каналу.</param>
public sealed record ServerPasswordLogin(string Password) : LoginData
{
    public override LoginType Type => LoginType.ServerPassword;
}
