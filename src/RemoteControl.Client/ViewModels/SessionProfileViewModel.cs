using RemoteControl.Client.Models;

namespace RemoteControl.Client.ViewModels;

/// <summary>Профиль сеанса в списке (обёртка модели для привязок).</summary>
public sealed class SessionProfileViewModel : ViewModelBase
{
    private string? _keyDisplayName;

    public SessionProfileViewModel(SessionProfile model) => Model = model;

    public SessionProfile Model { get; }

    public string Id => Model.Id;

    public string Name
    {
        get => Model.Name;
        set
        {
            if (Model.Name == value)
            {
                return;
            }

            Model.Name = value;
            OnPropertyChanged();
        }
    }

    public string Host
    {
        get => Model.Host;
        set
        {
            if (Model.Host == value)
            {
                return;
            }

            Model.Host = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Detail));
        }
    }

    public int Port
    {
        get => Model.Port;
        set
        {
            if (Model.Port == value)
            {
                return;
            }

            Model.Port = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Detail));
        }
    }

    public string? Group => Model.Group;

    public string Detail => Model.DisplayDetail;

    public string? LastError => Model.LastError;

    public string? KeyDisplayName
    {
        get => _keyDisplayName;
        set => SetProperty(ref _keyDisplayName, value);
    }

    public string AuthBadge => Model.AuthMode == "password" ? "ПАРОЛЬ" : "КЛЮЧ";

    public void Refresh() 
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Host));
        OnPropertyChanged(nameof(Port));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(LastError));
        OnPropertyChanged(nameof(AuthBadge));
        OnPropertyChanged(nameof(Group));
    }

    public void RefreshDetail()
    {
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(LastError));
    }
}
