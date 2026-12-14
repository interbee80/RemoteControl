using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.Login;

/// <summary>
/// Вход по файлу-ключу. Передаётся содержимое файла целиком; сервер сверяет его с
/// копиями в своём каталоге keys (хранятся только SHA-256).
/// </summary>
/// <param name="KeyBytes">Содержимое файла-ключа, 32…256 байт.</param>
/// <remarks>
/// Запись сравнивается по ссылке на массив, а не по содержимому: сравнивать байты
/// должен сервер (и он это делает за постоянное время).
/// </remarks>
public sealed record KeyFileLogin(byte[] KeyBytes) : LoginData
{
    public override LoginType Type => LoginType.KeyFile;
}
