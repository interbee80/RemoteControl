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

        RcPaths.EnsureClientLayout();
        Log.Configure(RcPaths.ClientLogDirectory, "client", LogLevel.Info, echoToConsole: false);

        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Fatal($"Необработанное исключение: {args.ExceptionObject}", category: "CLIENT");

        Log.Info($"RemoteControl Client {typeof(App).Assembly.GetName().Version} запущен.", category: "CLIENT");

        Shell = new MainViewModel(Dispatcher);
        var window = new MainWindow { DataContext = Shell };
        MainWindow = window;
        window.Show();

        Shell.Initialize();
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
