using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.Login;

/// <summary>
/// Вход по учётной записи Windows сервера, входящей в группу «Администраторы».
/// </summary>
/// <param name="UserName">Логин учётной записи на сервере.</param>
/// <param name="Password">Пароль учётной записи.</param>
public sealed record WindowsAccountLogin(string UserName, string Password) : LoginData
{
    public override LoginType Type => LoginType.WindowsAccount;
}
