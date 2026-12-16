using System.Windows.Controls;

namespace RemoteControl.Client.Interactive;

/// <summary>
/// Захват указателя в области удалённого экрана.
/// </summary>
/// <remarks>
/// Интерфейс, а не статика: захват курсора — это обращение к системе, и в тестах его нужно
/// подменять. Держит захват ровно один экземпляр на приложение — он создаётся в композиционном
/// корне и передаётся окнам.
/// </remarks>
public interface IMouseClip
{
    /// <summary>Запирает курсор в пределах области изображения.</summary>
    void Clip(Image host);

    /// <summary>Освобождает курсор.</summary>
    void Release();
}