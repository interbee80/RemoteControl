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
    private ClientLoginType _loginType = ClientLoginType.ServerPassword;
    private ServerPresence _presence = ServerPresence.Unknown;
    private string _serverVersionText = string.Empty;
    private string _serverVersion = string.Empty;
    private string _userName = string.Empty;

    /// <summary>
    /// Ключ хранится как base64 от байтов: в списке подключений это обычная строка, а не
    /// отдельный файл, который надо не потерять.
    /// </summary>
    private string _keyBase64 = string.Empty;
    private string _hint = string.Empty;

    /// <summary>Способы входа для выпадающего списка в окне параметров.</summary>
    public IReadOnlyList<ClientLoginType> LoginTypes { get; } =
    [
        ClientLoginType.ServerPassword,
        ClientLoginType.WindowsAccount,
        ClientLoginType.Key,
    ];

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



    /// <summary>Способ входа: пароль сервера, учётная запись Windows или ключ.</summary>
    public ClientLoginType LoginType
    {
        get => _loginType;
        set
        {
            if (SetProperty(ref _loginType, value))
            {
                OnPropertyChanged(nameof(IsServerPassword));
                OnPropertyChanged(nameof(IsWindowsAccount));
                OnPropertyChanged(nameof(IsKey));
                OnPropertyChanged(nameof(HasCredentials));
            }
        }
    }

    /// <summary>Имя учётной записи Windows (для входа по учётной записи).</summary>
    public string UserName
    {
        get => _userName;
        set
        {
            if (SetProperty(ref _userName, value))
            {
                OnPropertyChanged(nameof(HasCredentials));
            }
        }
    }

    /// <summary>Ключ в base64 (для входа по ключу).</summary>
    public string KeyBase64
    {
        get => _keyBase64;
        set
        {
            if (SetProperty(ref _keyBase64, value))
            {
                OnPropertyChanged(nameof(HasCredentials));
            }
        }
    }

    /// <summary>Подсказка в окне параметров (почему нельзя сохранить).</summary>
    public string Hint
    {
        get => _hint;
        set => SetProperty(ref _hint, value);
    }

    /// <summary>Поля для пароля сервера показаны.</summary>
    public bool IsServerPassword => _loginType == ClientLoginType.ServerPassword;

    /// <summary>Поля для учётной записи Windows показаны.</summary>
    public bool IsWindowsAccount => _loginType == ClientLoginType.WindowsAccount;

    /// <summary>Поля для ключа показаны.</summary>
    public bool IsKey => _loginType == ClientLoginType.Key;

    /// <summary>Данных для выбранного способа входа достаточно, чтобы подключиться.</summary>
    public bool HasCredentials => _loginType switch
    {
        ClientLoginType.ServerPassword => _password.Length > 0,
        ClientLoginType.WindowsAccount => _userName.Length > 0 && _password.Length > 0,
        ClientLoginType.Key => _keyBase64.Length > 0,
        _ => false,
    };

    /// <summary>Пароль (пароль сервера или учётной записи — смотря какой способ выбран).</summary>
    public string Password
    {
        get => _password;
        set
        {
            if (SetProperty(ref _password, value))
            {
                OnPropertyChanged(nameof(HasCredentials));
            }
        }
    }

    /// <summary>Подпись плитки: имя, а если его нет — адрес.</summary>
    public string Caption => string.IsNullOrWhiteSpace(_name) ? $"{_host}:{_port}" : _name;

    /// <summary>
    /// Состояние ПК: отвечает ли он на запрос обнаружения. Обновляет служба проверки, плитка
    /// показывает это цветом подписи и значка.
    /// </summary>
    public ServerPresence Presence
    {
        get => _presence;
        set
        {
            if (SetProperty(ref _presence, value))
            {
                OnPropertyChanged(nameof(PresenceText));
            }
        }
    }

    /// <summary>
    /// Версия сервера, полученная от него самого при пинге (Pong). Системное поле интерфейса:
    /// в файле подключений не сохраняется, при старте пустое — версия узнаётся только у живого
    /// сервера и к настройкам подключения не относится.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ServerVersion
    {
        get => _serverVersion;
        set
        {
            if (SetProperty(ref _serverVersion, value))
            {
                OnPropertyChanged(nameof(PresenceText));
            }
        }
    }

    /// <summary>Версия сервера, полученная из ответа на обнаружение (пусто, пока не ответил).</summary>
    public string ServerVersionText
    {
        get => _serverVersionText;
        set
        {
            if (SetProperty(ref _serverVersionText, value))
            {
                OnPropertyChanged(nameof(PresenceText));
            }
        }
    }

    /// <summary>Подпись состояния для подсказки на плитке.</summary>
    public string PresenceText => Presence switch
    {
        ServerPresence.Online => string.IsNullOrEmpty(ServerVersion)
            ? string.IsNullOrEmpty(ServerVersionText) ? "ПК в сети" : $"ПК в сети, сервер {ServerVersionText}"
            : $"ПК в сети, сервер {ServerVersion}",
        ServerPresence.Ping => "Проверяю…",
        ServerPresence.Offline => "Не отвечает",
        _ => "Состояние неизвестно",
    };

    /// <summary>Адрес и порт для второй строки плитки.</summary>
    public string Address => $"{_host}:{_port}";

    public override string ToString() => Caption;
}
