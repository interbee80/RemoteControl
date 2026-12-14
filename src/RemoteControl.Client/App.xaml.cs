using System.Windows;
using System.Windows.Threading;
using RemoteControl.Client.ViewModels;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Util;

namespace RemoteControl.Client;

public partial class App : Application
{
    public static MainViewModel? Shell { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ApplyDataDirectory(e.Args);
        RcPaths.EnsureClientLayout();
        Log.Configure(RcPaths.ClientLogDirectory, "client", ParseLogLevel(e.Args), echoToConsole: false);

        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Fatal($"Необработанное исключение: {args.ExceptionObject}", category: "CLIENT");

        Log.Info($"RemoteControl Client {typeof(App).Assembly.GetName().Version} запущен.", category: "CLIENT");

        // По умолчанию клиент работает на новом протоколе: отдельное окно подключения и
        // просмотра. Прежний интерфейс на старом протоколе поднимается флагом --classic.
        var classic = e.Args.Any(argument =>
            string.Equals(argument, "--classic", StringComparison.OrdinalIgnoreCase));

        if (!classic)
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose;

            // Быстрый просмотр конкретного сервера аргументами — отдельное окно без списка.
            if (V2.V2ViewWindow.TryParse(e.Args, out var viewHost, out var viewPort, out var viewPassword))
            {
                var quick = V2.V2ViewWindow.Create(viewHost, viewPort, viewPassword);
                MainWindow = quick;
                quick.Show();
                return;
            }

            // Обычный запуск: оболочка со списком подключений и вкладками текущих.
            var shell = new Shell.ShellWindow();
            MainWindow = shell;
            shell.Show();
            return;
        }

        Log.Info("Клиент запущен в прежнем режиме (--classic): старый протокол.", category: "CLIENT");

        Shell = new MainViewModel(Dispatcher);
        var window = new MainWindow { DataContext = Shell };
        MainWindow = window;
        window.Show();

        Shell.Initialize();
    }

    /// <summary>
    /// Уровень журнала из командной строки: <c>--log-level trace|debug|info|warning|error</c>.
    /// Нужен, чтобы при разборе проблем с вводом или картинкой можно было включить
    /// подробный журнал, не пересобирая клиент.
    /// </summary>
    private static LogLevel ParseLogLevel(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], "--log-level", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Enum.TryParse<LogLevel>(args[i + 1], ignoreCase: true, out var level))
            {
                return level;
            }

            return LogLevel.Info;
        }

        return LogLevel.Info;
    }

    /// <summary>
    /// Портативный режим: <c>--data-dir &lt;путь&gt;</c> переносит каталог клиента
    /// (профили, ключи, журналы) из %AppData%, как у сервера. Нужен для отладки,
    /// запуска с флешки и сквозных проверок, которые не должны трогать настройки
    /// основного клиента.
    /// </summary>
    private static void ApplyDataDirectory(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], "--data-dir", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = args[i + 1];
            if (!string.IsNullOrWhiteSpace(path))
            {
                try
                {
                    RcPaths.OverrideClientRoot(System.IO.Path.GetFullPath(path));
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Не удалось использовать каталог данных «{path}»: {ex.Message}",
                        "RemoteControl — ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }

            return;
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error($"Ошибка интерфейса: {e.Exception}", category: "CLIENT");

        // Диагностика при запуске из консоли: dotnet RemoteControl.Client.dll
        try
        {
            Console.Error.WriteLine("RemoteControl Client: " + e.Exception);
        }
        catch
        {
            // консоль недоступна — это нормально для GUI-приложения
        }

        MessageBox.Show(e.Exception.Message, "RemoteControl — ошибка", MessageBoxButton.OK,
            MessageBoxImage.Warning);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            Shell?.Shutdown();
        }
        catch (Exception ex)
        {
            Log.Warn($"Завершение работы: {ex.Message}", category: "CLIENT");
        }

        Log.Info("RemoteControl Client завершён.", category: "CLIENT");
        Log.Shutdown();
        base.OnExit(e);
    }
}
