namespace RemoteControl.Core.Protocol.V2.Protocols;

/// <summary>
/// Нарушение формата обмена: заголовок команды невозможно разобрать, длина данных
/// выходит за предел или поток закончился посреди команды. После такой ошибки продолжать
/// обмен по этому соединению нельзя — синхронизация кадров потеряна.
/// </summary>
public sealed class ProtocolException : Exception
{
    public ProtocolException(string message) : base(message)
    {
    }

    public ProtocolException(string message, Exception inner) : base(message, inner)
    {
    }
}
