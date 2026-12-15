using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace RemoteControl.Core.Mvvm;

/// <summary>
/// База всех моделей: уведомление об изменении свойств и учёт состояния «сохранено/изменено».
/// </summary>
/// <remarks>
/// Каждое изменение свойства поднимает <see cref="UpdatedAt"/>, а хранилище, записав модель,
/// отмечает <see cref="SaveAt"/>. Отсюда <see cref="Saved"/>: пока модель менялась после
/// сохранения, она считается несохранённой. Обе отметки пишутся в файл, поэтому состояние
/// переживает перезапуск.
/// </remarks>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Когда модель менялась последний раз.</summary>
    [JsonInclude]
    public DateTimeOffset UpdatedAt { get; protected set; } = DateTimeOffset.Now;

    /// <summary>Когда модель сохранялась последний раз.</summary>
    [JsonInclude]
    public DateTimeOffset SaveAt { get; protected set; } = DateTimeOffset.Now.AddSeconds(-1);

    /// <summary>Изменений после сохранения нет.</summary>
    [JsonIgnore]
    public bool Saved => SaveAt >= UpdatedAt;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// <summary>Присваивает значение и уведомляет об изменении, если значение другое.</summary>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        UpdatedAt = DateTimeOffset.Now;
        OnPropertyChanged(nameof(Saved));
        OnPropertyChanged(nameof(UpdatedAt));
        return true;
    }
}
