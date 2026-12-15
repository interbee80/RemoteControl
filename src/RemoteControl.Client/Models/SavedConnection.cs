using RemoteControl.Core.Mvvm;
namespace RemoteControl.Client.Models;

/// <summary>
/// Модель подключения: всё, что нужно и чтобы показать плитку, и чтобы подключиться.
/// </summary>
/// <remarks>
/// Пароль хранится прямо здесь, потому что других мест для данных подключения нет: слева
/// только плитки, а параметры меняются в отдельном окне. Пока пароль сохраняется в списке как
/// есть — шифрование добавим отдельным шагом (DPAPI), когда определимся с политикой хранения;
/// до тех пор файл списка считается чувствительным.
/// </remarks>
public sealed class SavedConnection : ObservableObject
{
    private string _name = string.Empty;
    private string _host = "127.0.0.1";
    private int _port = 7451;
    private string _password = string.Empty;

    /// <summary>Имя для плитки; пусто — показываем адрес.</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value))
            {
                OnPropertyChanged(nameof(Caption));
            }
        }
    }

    /// <summary>Адрес сервера.</summary>
    public string Host
    {
        get => _host;
        set
        {
            if (SetProperty(ref _host, value))
            {
                OnPropertyChanged(nameof(Caption));
                OnPropertyChanged(nameof(Address));
            }
        }
    }

    /// <summary>Порт сервера.</summary>
    public int Port
    {
        get => _port;
        set
        {
            if (SetProperty(ref _port, value))
            {
                OnPropertyChanged(nameof(Caption));
                OnPropertyChanged(nameof(Address));
            }
        }
    }

    /// <summary>Пароль сервера (пока без шифрования).</summary>
    public string Password
    {
        get => _password;
        set
        {
            if (SetProperty(ref _password, value))
            {
                OnPropertyChanged(nameof(HasPassword));
            }
        }
    }

    /// <summary>Пароль задан — подключение возможно без правки параметров.</summary>
    public bool HasPassword => _password.Length > 0;

    /// <summary>Подпись плитки: имя, а если его нет — адрес.</summary>
    public string Caption => string.IsNullOrWhiteSpace(_name) ? $"{_host}:{_port}" : _name;

    /// <summary>Адрес и порт для второй строки плитки.</summary>
    public string Address => $"{_host}:{_port}";

    public override string ToString() => Caption;
}
