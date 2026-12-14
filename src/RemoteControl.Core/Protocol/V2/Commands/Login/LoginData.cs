using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.Login;

/// <summary>
/// Данные входа: чем именно входит клиент. Вариант выбирается типом входа
/// (<see cref="ServerPasswordLogin"/>, <see cref="WindowsAccountLogin"/>,
/// <see cref="KeyFileLogin"/>), а не полем «режим» внутри данных — так невозможно
/// получить набор полей, не соответствующий типу.
/// </summary>
/// <remarks>
/// Абстрактная запись, а не дженерик: <c>LoginData&lt;T&gt;</c> не даёт ничего, кроме
/// лишнего параметра типа, — различие вариантов всё равно задаётся
/// <see cref="Type"/> и приведением в <c>switch</c>. Закрытые записи дают сравнение по
/// значению (кроме массивов) и неизменяемость, что удобно и на сервере, и в тестах.
/// </remarks>
public abstract record LoginData
{
    /// <summary>Тип входа, который попадёт в первое поле данных команды.</summary>
    public abstract LoginType Type { get; }
}
