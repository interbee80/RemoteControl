using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteControl.Client.Services;
using RemoteControl.Client.ViewModels;

namespace RemoteControl.Client;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        WindowChrome.UseDarkTitleBar(this);
        Loaded += OnLoaded;
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            Width = Math.Max(900, ViewModel.Settings.WindowWidth);
            Height = Math.Max(600, ViewModel.Settings.WindowHeight);
        }
    }

    private void OnProfileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel?.SelectedProfile is null)
        {
            return;
        }

        if (ViewModel.ConnectCommand.CanExecute(ViewModel.SelectedProfile))
        {
            ViewModel.ConnectCommand.Execute(ViewModel.SelectedProfile);
        }
    }

    private void OnCloseTab(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RemoteSessionViewModel session } && ViewModel is not null)
        {
            ViewModel.CloseSessionCommand.Execute(session);
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (ViewModel is not null)
        {
            ViewModel.Settings.WindowWidth = Width;
            ViewModel.Settings.WindowHeight = Height;
            ViewModel.Store.Save();
        }

        base.OnClosing(e);
    }
}
