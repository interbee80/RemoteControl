namespace RemoteControl.Core.Security;

/// <summary>
/// Ограничение перебора учётных данных: считает неудачные попытки входа и на время запирает
/// того, кто их накопил.
/// </summary>
/// <remarks>
/// Появилось вместе с остальными способами входа в v2: пока принимался только пароль сервера,
/// перебирать было почти нечего, а с файлом-ключом и учётной записью ПК попытки нужно считать.
/// Ключ — адрес клиента: блокируется адрес, а не весь сервер, иначе один шумный клиент закрыл бы
/// вход остальным. Успешный вход сбрасывает счётчик этого адреса.
/// </remarks>
public sealed class LoginThrottle
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (int Count, DateTime? LockedUntilUtc)> _attempts = new(StringComparer.Ordinal);
    private readonly int _maxAttempts;
    private readonly TimeSpan _lockout;

    /// <param name="maxAttempts">Сколько неудач подряд терпим.</param>
    /// <param name="lockout">На сколько запираем после последней терпимой неудачи.</param>
    public LoginThrottle(int maxAttempts = 6, TimeSpan? lockout = null)
    {
        _maxAttempts = Math.Max(1, maxAttempts);
        _lockout = lockout ?? TimeSpan.FromMinutes(5);
    }

    /// <summary>Сколько неудач терпим до блокировки.</summary>
    public int MaxAttempts => _maxAttempts;

    /// <summary>Сколько длится блокировка.</summary>
    public TimeSpan Lockout => _lockout;

    /// <summary>Заперт ли этот ключ прямо сейчас.</summary>
    public bool IsLocked(string key) => RemainingLockout(key) is not null;

    /// <summary>Сколько осталось до конца блокировки, или <c>null</c>, если не заперт.</summary>
    public TimeSpan? RemainingLockout(string key)
    {
        lock (_gate)
        {
            if (!_attempts.TryGetValue(key, out var state) || state.LockedUntilUtc is not { } until)
            {
                return null;
            }

            var left = until - DateTime.UtcNow;
            if (left > TimeSpan.Zero)
            {
                return left;
            }

            // Блокировка истекла — начинаем счёт заново.
            _attempts.Remove(key);
            return null;
        }
    }

    /// <summary>Учитывает неудачную попытку. Возвращает <c>true</c>, если этой попыткой ключ заперт.</summary>
    public bool RegisterFailure(string key)
    {
        lock (_gate)
        {
            var count = _attempts.TryGetValue(key, out var state) ? state.Count : 0;
            count++;
            if (count < _maxAttempts)
            {
                _attempts[key] = (count, null);
                return false;
            }

            _attempts[key] = (0, DateTime.UtcNow + _lockout);
            return true;
        }
    }

    /// <summary>Успешный вход: счётчик этого ключа забывается.</summary>
    public void Reset(string key)
    {
        lock (_gate)
        {
            _attempts.Remove(key);
        }
    }
}
