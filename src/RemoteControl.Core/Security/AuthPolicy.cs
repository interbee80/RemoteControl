using System.Security.Cryptography.X509Certificates;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol;
using RemoteControl.Core.Util;

namespace RemoteControl.Core.Security;

/// <summary>Учётная запись для входа по паролю (резервный/сервисный способ).</summary>
public sealed class UserRecord
{
    public string UserName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public Permissions Permissions { get; set; } = Permissions.Operator;
    public bool Enabled { get; set; } = true;
    public string? Comment { get; set; }
    public string CreatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
    public string? LastLoginUtc { get; set; }
    public string? LastLoginAddress { get; set; }
}

/// <summary>Политика аутентификации и список учётных записей сервера.</summary>
public sealed class AuthPolicy
{
    public bool AllowPasswordAuth { get; set; } = true;
    public bool AllowKeyFileAuth { get; set; } = true;

    /// <summary>Требовать клиентский сертификат даже при входе по паролю (двухфакторный режим).</summary>
    public bool RequireCertificate { get; set; }

    /// <summary>Предел прав, которые сервер может выдать (потолок политики).</summary>
    public Permissions MaxPermissions { get; set; } = Permissions.Full;

    /// <summary>Список отозванных отпечатков клиентских сертификатов (hex).</summary>
    public List<string> RevokedThumbprints { get; set; } = [];

    /// <summary>Белый список идентификаторов клиентов; пусто — разрешены все, выпущенные нашим УЦ.</summary>
    public List<string> AllowedClientIds { get; set; } = [];

    public int MaxFailedAttempts { get; set; } = 6;
    public int LockoutMinutes { get; set; } = 5;

    /// <summary>Запрещать подключение, если на сервере никто не вошёл в систему.</summary>
    public bool AllowWhenNoInteractiveUser { get; set; } = true;

    /// <summary>Максимум одновременных подключений (0 — без ограничения).</summary>
    public int MaxConnections { get; set; } = 8;

    public List<UserRecord> Users { get; set; } = [];

    private readonly Dictionary<string, FailureState> _failures = new(StringComparer.OrdinalIgnoreCase);

    public enum ResultKind
    {
        Success,
        BadCredentials,
        CertificateRequired,
        CertificateRejected,
        Revoked,
        NotAllowed,
        Disabled,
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
        public bool ViaCertificate { get; init; }
        public string? CertificateThumbprint { get; init; }
        public bool Success => Kind == ResultKind.Success;
    }

    private sealed class FailureState
    {
        public int Count;
        public DateTime? LockedUntilUtc;
    }

    /// <summary>
    /// Проверка подключения. <paramref name="clientCertificate"/> — сертификат, предъявленный в TLS
    /// (уже проверен на доверие к УЦ вызывающей стороной).
    /// </summary>
    public Result Authenticate(ClientHelloDto hello, X509Certificate2? clientCertificate, int activeConnections)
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
            return new Result { Kind = ResultKind.TooManyConnections, Error = $"Достигнут предел подключений ({MaxConnections})." };
        }

        var mode = hello.AuthMode ?? AuthModes.KeyFile;
        if (string.Equals(mode, AuthModes.Password, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateByPassword(hello, clientCertificate);
        }

        return AuthenticateByCertificate(hello, clientCertificate);
    }

    private Result AuthenticateByCertificate(ClientHelloDto hello, X509Certificate2? clientCertificate)
    {
        if (!AllowKeyFileAuth)
        {
            return new Result { Kind = ResultKind.PolicyDisabled, Error = "Вход по файлу-ключу запрещён политикой сервера." };
        }

        if (clientCertificate is null)
        {
            return new Result { Kind = ResultKind.CertificateRequired, Error = "Клиент не предъявил сертификат." };
        }

        var thumbprint = CertificateFactory.Thumbprint(clientCertificate);
        if (IsRevoked(thumbprint))
        {
            Log.Warn($"Отклонён отозванный сертификат {thumbprint}", nameof(AuthPolicy));
            return new Result { Kind = ResultKind.Revoked, Error = "Сертификат отозван администратором сервера." };
        }

        var clientId = CertificateFactory.ReadClientId(clientCertificate) ?? hello.ClientId ?? string.Empty;
        if (AllowedClientIds.Count > 0 && !AllowedClientIds.Contains(clientId, StringComparer.OrdinalIgnoreCase))
        {
            return new Result { Kind = ResultKind.NotAllowed, Error = $"Клиент «{clientId}» отсутствует в списке разрешённых." };
        }

        var permissions = CertificateFactory.ReadPermissions(clientCertificate);
        if (permissions == Permissions.None)
        {
            permissions = Permissions.Operator;
        }

        permissions &= MaxPermissions;
        if (permissions == Permissions.None)
        {
            return new Result { Kind = ResultKind.NotAllowed, Error = "Сертификату не выдано ни одного права." };
        }

        return new Result
        {
            Kind = ResultKind.Success,
            ClientId = clientId,
            DisplayName = string.IsNullOrWhiteSpace(hello.ClientName) ? clientId : hello.ClientName,
            Permissions = permissions,
            ViaCertificate = true,
            CertificateThumbprint = thumbprint,
        };
    }

    private Result AuthenticateByPassword(ClientHelloDto hello, X509Certificate2? clientCertificate)
    {
        if (!AllowPasswordAuth)
        {
            return new Result { Kind = ResultKind.PolicyDisabled, Error = "Вход по паролю запрещён. Используйте файл-ключ." };
        }

        if (RequireCertificate && clientCertificate is null)
        {
            return new Result { Kind = ResultKind.CertificateRequired, Error = "Политика требует клиентский сертификат." };
        }

        var userName = hello.UserName?.Trim() ?? string.Empty;
        if (userName.Length == 0 || string.IsNullOrEmpty(hello.Password))
        {
            return new Result { Kind = ResultKind.BadCredentials, Error = "Не указан логин или пароль." };
        }

        var state = GetFailureState(userName);
        if (state.LockedUntilUtc is { } until && until > DateTime.UtcNow)
        {
            var left = (int)Math.Ceiling((until - DateTime.UtcNow).TotalSeconds);
            return new Result
            {
                Kind = ResultKind.LockedOut,
                Error = $"Слишком много неудачных попыток. Повторите через {left} с.",
            };
        }

        var user = Users.FirstOrDefault(u => string.Equals(u.UserName, userName, StringComparison.OrdinalIgnoreCase));
        if (user is null || !PasswordHasher.Verify(hello.Password, user.PasswordHash))
        {
            RegisterFailure(userName, state);
            Log.Warn($"Неудачный вход по паролю: «{userName}»", nameof(AuthPolicy));
            return new Result { Kind = ResultKind.BadCredentials, Error = "Неверный логин или пароль." };
        }

        if (!user.Enabled)
        {
            return new Result { Kind = ResultKind.Disabled, Error = "Учётная запись отключена." };
        }

        var permissions = user.Permissions & MaxPermissions;
        if (permissions == Permissions.None)
        {
            return new Result { Kind = ResultKind.NotAllowed, Error = "Учётной записи не выдано ни одного права." };
        }

        ResetFailures(userName);
        user.LastLoginUtc = DateTime.UtcNow.ToString("O");

        return new Result
        {
            Kind = ResultKind.Success,
            ClientId = "user:" + user.UserName,
            DisplayName = string.IsNullOrWhiteSpace(hello.ClientName) ? user.UserName : hello.ClientName,
            Permissions = permissions,
            ViaCertificate = false,
            CertificateThumbprint = clientCertificate is null ? null : CertificateFactory.Thumbprint(clientCertificate),
        };
    }

    public bool IsRevoked(string? thumbprint)
        => RevokedThumbprints.Any(t => CertificateFactory.ThumbprintEquals(t, thumbprint));

    public void Revoke(string thumbprint, bool revoke = true)
    {
        var existing = RevokedThumbprints.FirstOrDefault(t => CertificateFactory.ThumbprintEquals(t, thumbprint));
        if (revoke)
        {
            if (existing is null)
            {
                RevokedThumbprints.Add(thumbprint.ToUpperInvariant());
            }
        }
        else if (existing is not null)
        {
            RevokedThumbprints.Remove(existing);
        }
    }

    private FailureState GetFailureState(string userName)
    {
        lock (_failures)
        {
            if (!_failures.TryGetValue(userName, out var state))
            {
                state = new FailureState();
                _failures[userName] = state;
            }

            return state;
        }
    }

    private void RegisterFailure(string userName, FailureState state)
    {
        lock (_failures)
        {
            state.Count++;
            if (MaxFailedAttempts > 0 && state.Count >= MaxFailedAttempts)
            {
                state.LockedUntilUtc = DateTime.UtcNow.AddMinutes(Math.Max(1, LockoutMinutes));
                state.Count = 0;
                Log.Warn($"Учётная запись «{userName}» временно заблокирована на {LockoutMinutes} мин.",
                    nameof(AuthPolicy));
            }
        }
    }

    private void ResetFailures(string userName)
    {
        lock (_failures)
        {
            _failures.Remove(userName);
        }
    }

    public static AuthPolicy CreateDefault()
    {
        var policy = new AuthPolicy();
        var password = PasswordHasher.Generate(24);
        policy.Users.Add(new UserRecord
        {
            UserName = "admin",
            PasswordHash = PasswordHasher.Hash(password),
            Permissions = Permissions.Full,
            Comment = "Создано автоматически при установке. Смените пароль!",
        });
        policy.InitialAdminPassword = password;
        return policy;
    }

    /// <summary>Заполняется только при первичном создании политики — чтобы показать пароль один раз.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? InitialAdminPassword { get; set; }
}
