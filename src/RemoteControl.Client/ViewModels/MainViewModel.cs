using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using RemoteControl.Client.Models;
using RemoteControl.Client.Services;
using RemoteControl.Client.Views;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol;

namespace RemoteControl.Client.ViewModels;

/// <summary>Главное окно: список сохранённых сеансов и вкладки активных подключений.</summary>
public sealed class MainViewModel : ViewModelBase
{
    private readonly Dispatcher _dispatcher;
    private readonly SessionStore _store = new();
    private readonly ClientKeyStore _keyStore = new();

    private SessionProfileViewModel? _selectedProfile;
    private RemoteSessionViewModel? _selectedSession;
    private string _statusLine = "Готово";
    private string _filterText = string.Empty;

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;

        AddProfileCommand = new AsyncRelayCommand(AddProfileAsync);
        EditProfileCommand = new AsyncRelayCommand(EditProfileAsync, () => SelectedProfile is not null);
        DeleteProfileCommand = new AsyncRelayCommand(DeleteProfileAsync, () => SelectedProfile is not null);
        DuplicateProfileCommand = new AsyncRelayCommand(DuplicateProfileAsync, () => SelectedProfile is not null);
        ConnectCommand = new AsyncRelayCommand(_ => ConnectAsync(_ as SessionProfileViewModel ?? SelectedProfile),
            _ => (_ as SessionProfileViewModel ?? SelectedProfile) is not null);
        ImportKeyCommand = new AsyncRelayCommand(ImportKeyAsync);
        ManageKeysCommand = new AsyncRelayCommand(ManageKeysAsync);
        FindServersCommand = new AsyncRelayCommand(FindServersAsync);
        CloseSessionCommand = new AsyncRelayCommand(_ => CloseSessionAsync(_ as RemoteSessionViewModel ?? SelectedSession),
            _ => (_ as RemoteSessionViewModel ?? SelectedSession) is not null);
        RefreshKeysCommand = new RelayCommand(RefreshKeys);
        OpenLogsCommand = new RelayCommand(OpenLogs);
    }

    public ObservableCollection<SessionProfileViewModel> Profiles { get; } = [];

    public ObservableCollection<RemoteSessionViewModel> Sessions { get; } = [];

    public ObservableCollection<KeyEntry> Keys { get; } = [];

    public SessionStore Store => _store;

    public ClientKeyStore KeyStore => _keyStore;

    public ClientSettings Settings => _store.Settings;

    public string Title => "RemoteControl — удалённое управление";

    public SessionProfileViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public RemoteSessionViewModel? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (SetProperty(ref _selectedSession, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string StatusLine
    {
        get => _statusLine;
        set => SetProperty(ref _statusLine, value);
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value))
            {
                ApplyFilter();
            }
        }
    }

    public AsyncRelayCommand AddProfileCommand { get; }
    public AsyncRelayCommand EditProfileCommand { get; }
    public AsyncRelayCommand DeleteProfileCommand { get; }
    public AsyncRelayCommand DuplicateProfileCommand { get; }
    public AsyncRelayCommand ConnectCommand { get; }
    public AsyncRelayCommand ImportKeyCommand { get; }
    public AsyncRelayCommand ManageKeysCommand { get; }

    /// <summary>Поиск серверов RemoteControl в локальной сети (UDP-рассылка).</summary>
    public AsyncRelayCommand FindServersCommand { get; }

    public AsyncRelayCommand CloseSessionCommand { get; }
    public RelayCommand RefreshKeysCommand { get; }
    public RelayCommand OpenLogsCommand { get; }

    private readonly List<SessionProfileViewModel> _allProfiles = [];

    public void Initialize()
    {
        _store.Load();
        RefreshKeys();

        foreach (var profile in _store.Settings.Profiles)
        {
            var vm = new SessionProfileViewModel(profile);
            _allProfiles.Add(vm);
            Profiles.Add(vm);
        }

        SelectedProfile = Profiles.FirstOrDefault(p => p.Id == _store.Settings.LastProfileId) ?? Profiles.FirstOrDefault();

        if (Profiles.Count == 0)
        {
            StatusLine = "Добавьте сеанс, импортируйте файл-ключ (.rckey) или найдите серверы в сети";
        }
        else
        {
            StatusLine = $"Сохранённых сеансов: {Profiles.Count}, ключей: {Keys.Count}";
        }

        Log.Info($"Клиент готов: сеансов {Profiles.Count}, ключей {Keys.Count}", nameof(MainViewModel));
    }

    public void RefreshKeys()
    {
        Keys.Clear();
        foreach (var key in _keyStore.List())
        {
            Keys.Add(key);
        }

        foreach (var profile in _allProfiles)
        {
            profile.KeyDisplayName = string.IsNullOrEmpty(profile.Model.KeyId)
                ? null
                : Keys.FirstOrDefault(k => k.KeyId == profile.Model.KeyId)?.DisplayName ?? profile.Model.KeyId;
        }
    }

    private void ApplyFilter()
    {
        var filter = FilterText?.Trim() ?? string.Empty;
        Profiles.Clear();
        foreach (var profile in _allProfiles)
        {
            if (filter.Length == 0 ||
                profile.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                profile.Host.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                (profile.Model.Notes?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                Profiles.Add(profile);
            }
        }
    }

    private async Task AddProfileAsync()
    {
        var profile = new SessionProfile
        {
            Name = "Новый сеанс",
            KeyId = Keys.FirstOrDefault()?.KeyId,
        };

        if (await ShowEditorAsync(profile, isNew: true).ConfigureAwait(true))
        {
            _store.AddOrUpdate(profile);
            var vm = new SessionProfileViewModel(profile);
            _allProfiles.Add(vm);
            RefreshKeys();
            ApplyFilter();
            SelectedProfile = vm;
            StatusLine = $"Сеанс «{profile.Name}» создан";
        }
    }

    private async Task EditProfileAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var clone = SelectedProfile.Model.Clone();
        if (await ShowEditorAsync(clone, isNew: false).ConfigureAwait(true))
        {
            CopyInto(clone, SelectedProfile.Model);
            _store.AddOrUpdate(SelectedProfile.Model);
            SelectedProfile.Refresh();
            SelectedProfile.KeyDisplayName = Keys.FirstOrDefault(k => k.KeyId == SelectedProfile.Model.KeyId)?.DisplayName;
            StatusLine = $"Сеанс «{SelectedProfile.Name}» сохранён";
        }
    }

    private async Task DuplicateProfileAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var copy = SelectedProfile.Model.Clone();
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Name = SelectedProfile.Name + " (копия)";
        copy.ConnectCount = 0;
        copy.LastConnectedUtc = null;
        _store.AddOrUpdate(copy);

        var vm = new SessionProfileViewModel(copy);
        _allProfiles.Add(vm);
        ApplyFilter();
        SelectedProfile = vm;
        await Task.CompletedTask.ConfigureAwait(true);
    }

    private async Task DeleteProfileAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var result = MessageBox.Show($"Удалить сеанс «{SelectedProfile.Name}»?", "RemoteControl",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        _store.Remove(SelectedProfile.Model);
        _allProfiles.Remove(SelectedProfile);
        ApplyFilter();
        SelectedProfile = Profiles.FirstOrDefault();
        StatusLine = "Сеанс удалён";
        await Task.CompletedTask.ConfigureAwait(true);
    }

    private async Task ConnectAsync(SessionProfileViewModel? profile)
    {
        if (profile is null)
        {
            return;
        }

        var existing = Sessions.FirstOrDefault(s => s.Profile.Id == profile.Id && s.IsConnected);
        if (existing is not null)
        {
            SelectedSession = existing;
            return;
        }

        if (string.IsNullOrEmpty(profile.Model.KeyId) && profile.Model.AuthMode == AuthModes.KeyFile)
        {
            var answer = MessageBox.Show(
                "Для этого сеанса не выбран файл-ключ.\n\nИмпортировать файл-ключ (.rckey) сейчас?",
                "RemoteControl", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                await ImportKeyAsync().ConfigureAwait(true);
                if (Keys.Count == 0)
                {
                    return;
                }

                profile.Model.KeyId = Keys[0].KeyId;
            }
        }

        var session = new RemoteSessionViewModel(profile, _store, _keyStore, _dispatcher);
        session.Closed += () => _dispatcher.InvokeAsync(() => OnSessionClosed(session));
        Sessions.Add(session);
        SelectedSession = session;
        _store.Settings.LastProfileId = profile.Id;
        _store.Save();

        StatusLine = $"Подключение к «{profile.Name}»…";
        await session.ConnectAsync().ConfigureAwait(true);
        StatusLine = session.IsConnected
            ? $"Подключено: {profile.Name} ({session.StatusText})"
            : $"Ошибка: {session.ErrorText}";
        profile.RefreshDetail();
    }

    private void OnSessionClosed(RemoteSessionViewModel session)
    {
        if (!session.IsConnected && session.ErrorText is not null)
        {
            StatusLine = $"Сеанс «{session.Profile.Name}»: {session.ErrorText}";
        }

        session.Profile.RefreshDetail();
    }

    private async Task CloseSessionAsync(RemoteSessionViewModel? session)
    {
        if (session is null)
        {
            return;
        }

        await session.DisposeAsync().ConfigureAwait(true);
        Sessions.Remove(session);
        SelectedSession = Sessions.LastOrDefault();
        session.Profile.RefreshDetail();
        StatusLine = $"Сеанс «{session.Profile.Name}» закрыт";
    }

    /// <summary>
    /// Поиск серверов в локальной сети: широковещательный UDP-запрос, затем создание
    /// профилей сеансов для выбранных серверов.
    /// </summary>
    private async Task FindServersAsync()
    {
        var window = new DiscoveryWindow(_store.Settings.DiscoveryPort,
            _store.Settings.DiscoveryTimeoutSeconds, _store.Settings.DiscoveryConnectSingle)
        {
            Owner = Application.Current.MainWindow,
        };

        if (window.ShowDialog() != true || window.SelectedServers.Count == 0)
        {
            return;
        }

        _store.Settings.DiscoveryPort = window.DiscoveryPort;
        _store.Settings.DiscoveryTimeoutSeconds = window.TimeoutSeconds;
        _store.Settings.DiscoveryConnectSingle = window.ConnectSingle;
        _store.Save();

        var created = new List<SessionProfileViewModel>();
        var alreadyKnown = 0;

        foreach (var found in window.SelectedServers)
        {
            var host = found.Address.ToString();
            var existing = _allProfiles.FirstOrDefault(p =>
                string.Equals(p.Model.Host, host, StringComparison.OrdinalIgnoreCase) &&
                p.Model.Port == found.Response.Port);

            if (existing is not null)
            {
                alreadyKnown++;
                SelectedProfile = existing;
                continue;
            }

            var keyAuthAllowed = found.Response.KeyFileAuthAllowed;
            var profile = new SessionProfile
            {
                Name = found.DisplayName,
                Host = host,
                Port = found.Response.Port,
                AuthMode = keyAuthAllowed ? AuthModes.KeyFile : AuthModes.Password,
                KeyId = keyAuthAllowed ? Keys.FirstOrDefault()?.KeyId : null,
                UserName = keyAuthAllowed ? null : "admin",
                Group = "Найдено в сети",
                Notes = $" Найден автоматически {DateTime.Now:dd.MM.yyyy HH:mm}. " +
                        $"Способы входа: {found.Capabilities}. Сервер {found.Response.ServerVersion}, " +
                        $"ОС {found.Response.OsVersion}.",
                QualityPreset = QualityPresets.Balanced,
            };

            _store.AddOrUpdate(profile);
            var viewModel = new SessionProfileViewModel(profile);
            _allProfiles.Add(viewModel);
            created.Add(viewModel);

            Log.Info($"Из поиска добавлен сеанс «{profile.Name}» ({profile.Address}).", nameof(MainViewModel));
        }

        RefreshKeys();
        ApplyFilter();

        if (created.Count > 0)
        {
            SelectedProfile = created[^1];
            StatusLine = $"Из поиска добавлено сеансов: {created.Count}" +
                         (alreadyKnown > 0 ? $" (уже были: {alreadyKnown})" : string.Empty);
        }
        else if (alreadyKnown > 0)
        {
            StatusLine = "Найденные серверы уже есть в списке сеансов.";
        }

        if (created.Count == 1 && window.ConnectSingle)
        {
            await ConnectAsync(created[0]).ConfigureAwait(true);
        }
    }

    private async Task ImportKeyAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите файл-ключ RemoteControl",
            Filter = "Файл-ключ RemoteControl (*.rckey)|*.rckey|Все файлы (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var password = PasswordPromptWindow.Ask("Пароль файла-ключа",
            "Введите пароль файла-ключа (если он не задан — оставьте поле пустым).");
        if (password is null)
        {
            return;
        }

        var entry = _keyStore.Import(dialog.FileName, password, rememberPassword: true, out var error);
        if (entry is null)
        {
            MessageBox.Show("Не удалось импортировать файл-ключ:\n\n" + error, "RemoteControl",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        RefreshKeys();
        StatusLine = $"Импортирован ключ «{entry.DisplayName}» ({entry.Permissions})";

        // Обновляем профиль, если host совпадает по имени.
        var profile = SelectedProfile;
        if (profile is not null)
        {
            profile.Model.KeyId = entry.KeyId;
            profile.Model.AuthMode = AuthModes.KeyFile;
            if (!string.IsNullOrEmpty(entry.ServerHost) &&
                (profile.Model.Host is "127.0.0.1" or "localhost" or ""))
            {
                profile.Model.Host = entry.ServerHost;
            }

            if (entry.ServerPort > 0)
            {
                profile.Model.Port = entry.ServerPort;
            }

            _store.AddOrUpdate(profile.Model);
            profile.Refresh();
            profile.KeyDisplayName = entry.DisplayName;
        }

        await Task.CompletedTask.ConfigureAwait(true);
    }

    private async Task ManageKeysAsync()
    {
        var window = new KeyManagerWindow(Keys, _keyStore) { Owner = Application.Current.MainWindow };
        window.ShowDialog();
        RefreshKeys();
        await Task.CompletedTask.ConfigureAwait(true);
    }

    private void OpenLogs()
    {
        try
        {
            var directory = Core.Util.RcPaths.ClientLogDirectory;
            Core.Util.RcPaths.EnsureDirectory(directory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(directory)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось открыть журнал: " + ex.Message, "RemoteControl");
        }
    }

    private Task<bool> ShowEditorAsync(SessionProfile profile, bool isNew)
    {
        var window = new SessionEditorWindow(profile, Keys.ToList(), isNew)
        {
            Owner = Application.Current.MainWindow,
        };

        return Task.FromResult(window.ShowDialog() == true);
    }

    private static void CopyInto(SessionProfile source, SessionProfile target)
    {
        target.Name = source.Name;
        target.Host = source.Host;
        target.Port = source.Port;
        target.AuthMode = source.AuthMode;
        target.KeyId = source.KeyId;
        target.UserName = source.UserName;
        target.ProtectedPassword = source.ProtectedPassword;
        target.ProtectedKeyPassword = source.ProtectedKeyPassword;
        target.Group = source.Group;
        target.Notes = source.Notes;
        target.QualityPreset = source.QualityPreset;
        target.MaxFps = source.MaxFps;
        target.JpegQuality = source.JpegQuality;
        target.Scale = source.Scale;
        target.UseCustomQuality = source.UseCustomQuality;
        target.EnableSystemAudio = source.EnableSystemAudio;
        target.EnableMicrophoneToServer = source.EnableMicrophoneToServer;
        target.PlaybackVolume = source.PlaybackVolume;
        target.AutoReconnect = source.AutoReconnect;
        target.DrawCursor = source.DrawCursor;
    }

    private void RaiseCommandStates()
    {
        EditProfileCommand.RaiseCanExecuteChanged();
        DeleteProfileCommand.RaiseCanExecuteChanged();
        DuplicateProfileCommand.RaiseCanExecuteChanged();
        CloseSessionCommand.RaiseCanExecuteChanged();
        ConnectCommand.RaiseCanExecuteChanged();
    }

    public void Shutdown()
    {
        foreach (var session in Sessions.ToList())
        {
            try
            {
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Warn($"Закрытие сеанса: {ex.Message}", nameof(MainViewModel));
            }
        }

        Sessions.Clear();
        _store.Save();
    }
}
