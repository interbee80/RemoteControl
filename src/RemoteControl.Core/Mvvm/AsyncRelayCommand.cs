using System.Windows.Input;

namespace RemoteControl.Core.Mvvm;

/// <summary>
/// Команда для асинхронной работы: пока задача выполняется, команда недоступна — так
/// повторное нажатие не запускает вторую операцию поверх первой.
/// </summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Func<object?, bool>? _canExecute;
    private bool _running;

    public AsyncRelayCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !_running && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        _running = true;
        Refresh();
        try
        {
            await _execute(parameter).ConfigureAwait(true);
        }
        finally
        {
            _running = false;
            Refresh();
        }
    }

    /// <summary>Пересчитать доступность команды.</summary>
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
