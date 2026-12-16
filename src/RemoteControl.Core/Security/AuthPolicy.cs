using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Util;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Security;

/// <summary>
/// Политика аутентификации сервера. Три способа входа, ни один не требует сертификатов
/// и выдачи чего-либо через УЦ:
/// <list type="bullet">
///   <item>пароль сервера — задаётся установщиком (или генерируется им);</item>
///   <item>файл-ключ — произвольные байты 32…256, копия файла лежит в каталоге keys сервера;</item>
///   <item>учётная запись Windows на сервере, входящая в группу «Администраторы».</item>
/// </list>
/// Все способы дают права не выше <see cref="MaxPermissions"/>.
/// </summary>
public sealed class AuthPolicy
{
    /// <summary>Вход по паролю сервера разрешён (и пароль задан).</summary>
    public bool AllowServerPassword { get; set; } = true;

    /// <summary>Вход по файлу-ключу разрешён.</summary>
    public bool AllowKeyFile { get; set; } = true;

    /// <summary>Вход по учётной записи Windows сервера разрешён.</summary>
    public bool AllowWindowsAccount { get; set; } = true;

    /// <summary>PBKDF2-хеш пароля сервера. Пусто — пароль не задан.</summary>
    public string ServerPasswordHash { get; set; } = string.Empty;

    /// <summary>Потолок прав, которые сервер выдаёт при любом способе входа.</summary>
    public Permissions MaxPermissions { get; set; } = Permissions.Full;

    public int MaxFailedAttempts { get; set; } = 6;
    public int LockoutMinutes { get; set; } = 5;

    /// <summary>Запрещать подключение, если на сервере никто не вошёл в систему.</summary>
    public bool AllowWhenNoInteractiveUser { get; set; } = true;

    /// <summary>Максимум одновременных подключений (0 — без ограничения).</summary>
    public int MaxConnections { get; set; } = 8;

    /// <summary>
    /// Заполняется только при первичном создании политики, чтобы показать пароль один раз.
    /// В файл не сохраняется.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? InitialPassword { get; set; }

    public bool HasServerPassword => !string.IsNullOrEmpty(ServerPasswordHash);

    private readonly Dictionary<string, FailureState> _failures = new(StringComparer.OrdinalIgnoreCase);

    private readonly KeyFileStore _keyFiles = new(RcPaths.ServerKeysDirectory);

    public KeyFileStore KeyFiles => _keyFiles;

    public enum ResultKind
    {
        Success,
        BadCredentials,
        NotAllowed,
        LockedOut,
        TooManyConnections,
        PolicyDisabled,
        ProtocolMismatch,
    }

    public sealed class Result
    {
        public ResultKind Kind { get; init; }
        public string? Error { get; init; }
        public string ClientId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public Permissions Permissions { get; init; }

        /// <summary>Человекочитаемый способ входа — для журнала и интерфейса.</summary>
        public string AuthMethod { get; init; } = string.Empty;

        public bool Success => Kind == ResultKind.Success;
    }

    private sealed class FailureState
    {
        public int Count;
        public DateTime? LockedUntilUtc;
    }

    /// <summary>Способы входа, которые сейчас разрешены политикой.</summary>
    public List<string> EnabledAuthModes()
    {
        var modes = new List<string>(3);
        if (AllowServerPassword && HasServerPassword)
        {
            modes.Add(AuthModes.ServerPassword);
        }

        if (AllowKeyFile)
        {
            modes.Add(AuthModes.KeyFile);
        }

        if (AllowWindowsAccount)
        {
            modes.Add(AuthModes.WindowsAccount);
        }

        return modes;
    }

    /// <summary>
    /// Проверка подключения. <paramref name="clientAddress"/> нужен для ограничения
    /// перебора: блокировка ведётся по паре «источник + способ входа».
    /// </summary>
    public Result Authenticate(ClientHelloDto hello, int activeConnections, string clientAddress = "")
    {
        if (hello.ProtocolVersion != RcJson.ProtocolVersion)
        {
            return new Result
            {
                Kind = ResultKind.ProtocolMismatch,
                Error = $"Версия протокола клиента {hello.ProtocolVersion}, сервер поддерживает {RcJson.ProtocolVersion}.",
            };
        }

        if (MaxConnections > 0 && activeConnections > MaxConnections)
        {
            return new Result
            {
                Kind = ResultKind.TooManyConnections,
                Error = $"Достигнут предел подключений ({MaxConnections}).",
            };
        }

        var mode = (hello.AuthMode ?? AuthModes.ServerPassword).Trim().ToLowerInvariant();
        return mode switch
        {
            AuthModes.ServerPassword => AuthenticateServerPassword(hello, clientAddress),
            AuthModes.KeyFile => AuthenticateKeyFile(hello, clientAddress),
            AuthModes.WindowsAccount => AuthenticateWindowsAccount(hello, clientAddress),
            _ => new Result
            {
                Kind = ResultKind.PolicyDisabled,
                Error = $"Неизвестный способ входа «{hello.AuthMode}».",
            },
        };
    }

    // ------------------------------------------------------------- способы входа

    private Result AuthenticateServerPassword(ClientHelloDto hello, string clientAddress)
    {
        if (!AllowServerPassword || !HasServerPassword)
        {
            return new Result
            {
                Kind = ResultKind.PolicyDisabled,
                Error = "Вход по паролю сервера запрещён или пароль не задан.",
            };
        }

        if (string.IsNullOrEmpty(hello.Password))
        {
            return new Result { Kind = ResultKind.BadCredentials, Error = "Не указан пароль сервера." };
        }

        var lockKey = "password|" + clientAddress;
        if (IsLockedOut(lockKey, out var lockedResult))
        {
            return lockedResult;
        }

        if (!PasswordHasher.Verify(hello.Password, ServerPasswordHash))
        {
            RegisterFailure(lockKey);
            Log.Warn($"Неудачный вход по паролю сервера с {clientAddress}", nameof(AuthPolicy));
            return new Result { Kind = ResultKind.BadCredentials, Error = "Неверный пароль сервера." };
        }

        ResetFailures(lockKey);
        return Success(hello, "password", "по паролю сервера");
    }

    private Result AuthenticateKeyFile(ClientHelloDto hello, string clientAddress)
    {
        if (!AllowKeyFile)
        {
            return new Result { Kind = ResultKind.PolicyDisabled, Error = "Вход по файлу-ключу запрещён политикой сервера." };
        }

        if (string.IsNullOrEmpty(hello.KeyFileBytesBase64))
        {
            return new Result { Kind = ResultKind.BadCredentials, Error = "Клиент не передал файл-ключ." };
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(hello.KeyFileBytesBase64);
        }
        catch (FormatException)
        {
            return new Result { Kind = ResultKind.BadCredentials, Error = "Файл-ключ передан в неверном виде." };
        }

        var lockKey = "keyfile|" + clientAddress;
        if (IsLockedOut(lockKey, out var lockedResult))
        {
            return lockedResult;
        }

        if (!_keyFiles.TryMatch(bytes, out var fileName))
        {
            RegisterFailure(lockKey);
            Log.Warn($"Неудачный вход по файлу-ключу с {clientAddress}", nameof(AuthPolicy));
            return new Result { Kind = ResultKind.BadCredentials, Error = "Файл-ключ не найден на сервере." };
        }

        ResetFailures(lockKey);
        return Success(hello, "key:" + fileName, $"по файлу-ключу «{fileName}»");
    }

    private Result AuthenticateWindowsAccount(ClientHelloDto hello, string clientAddress)
    {
        if (!AllowWindowsAccount)
        {
            return new Result
            {
                Kind = ResultKind.PolicyDisabled,
                Error = "Вход по учётной записи Windows запрещён политикой сервера.",
            };
        }

        var userName = hello.UserName?.Trim() ?? string.Empty;
        if (userName.Length == 0 || string.IsNullOrEmpty(hello.Password))
        {
            return new Result { Kind = ResultKind.BadCredentials, Error = "Не указан логин или пароль учётной записи." };
        }

        var lockKey = "windows|" + clientAddress;
        if (IsLockedOut(lockKey, out var lockedResult))
        {
            return lockedResult;
        }

        if (!WindowsAccountAuth.TryAuthenticateAdmin(userName, hello.Password, out var displayName, out var error))
        {
            RegisterFailure(lockKey);
            Log.Warn($"Неудачный вход по учётной записи «{userName}» с {clientAddress}: {error}", nameof(AuthPolicy));
            return new Result { Kind = ResultKind.BadCredentials, Error = error };
        }

        ResetFailures(lockKey);
        var result = Success(hello, "windows:" + displayName, $"по учётной записи ПК {displayName}");
        return new Result
        {
            Kind = result.Kind,
            ClientId = result.ClientId,
            DisplayName = displayName,
            Permissions = result.Permissions,
            AuthMethod = result.AuthMethod,
        };
    }

    private Result Success(ClientHelloDto hello, string clientId, string authMethod)
    {
        var permissions = MaxPermissions;
        if (permissions == Permissions.None)
        {
            return new Result { Kind = ResultKind.NotAllowed, Error = "Политика не выдаёт ни одного права." };
        }

        return new Result
        {
            Kind = ResultKind.Success,
            ClientId = clientId,
            DisplayName = string.IsNullOrWhiteSpace(hello.ClientName) ? clientId : hello.ClientName,
            Permissions = permissions,
            AuthMethod = authMethod,
        };
    }

    // ------------------------------------------------------------- ограничение перебора

    private bool IsLockedOut(string lockKey, out Result result)
    {
        result = null!;
        lock (_failures)
        {
            if (!_failures.TryGetValue(lockKey, out var state) ||
                state.LockedUntilUtc is not { } until ||
                until <= DateTime.UtcNow)
            {
                return false;
            }

            var left = (int)Math.Ceiling((until - DateTime.UtcNow).TotalSeconds);
            result = new Result
            {
                Kind = ResultKind.LockedOut,
                Error = $"Слишком много неудачных попыток. Повторите через {left} с.",
            };
            return true;
        }
    }

    private void RegisterFailure(string lockKey)
    {
        lock (_failures)
        {
            if (!_failures.TryGetValue(lockKey, out var state))
            {
                state = new FailureState();
                _failures[lockKey] = state;
            }

            state.Count++;
            if (MaxFailedAttempts > 0 && state.Count >= MaxFailedAttempts)
            {
                state.LockedUntilUtc = DateTime.UtcNow.AddMinutes(Math.Max(1, LockoutMinutes));
                state.Count = 0;
                Log.Warn($"Вход с «{lockKey}» временно заблокирован на {LockoutMinutes} мин.", nameof(AuthPolicy));
            }
        }
    }

    private void ResetFailures(string lockKey)
    {
        lock (_failures)
        {
            _failures.Remove(lockKey);
        }
    }

    /// <summary>
    /// Политика по умолчанию: пароль задан (или сгенерирован), файл-ключ и учётная запись
    /// Windows разрешены. Сгенерированный пароль доступен через <see cref="InitialPassword"/>.
    /// </summary>
    public static AuthPolicy CreateDefault(string? password = null)
    {
        var policy = new AuthPolicy();
        var effective = string.IsNullOrWhiteSpace(password) ? PasswordHasher.Generate(20) : password;
        policy.ServerPasswordHash = PasswordHasher.Hash(effective);
        policy.InitialPassword = string.IsNullOrWhiteSpace(password) ? effective : null;
        return policy;
    }

    /// <summary>Задать (или сменить) пароль сервера.</summary>
    public void SetServerPassword(string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        ServerPasswordHash = PasswordHasher.Hash(password);
        AllowServerPassword = true;
    }
}
