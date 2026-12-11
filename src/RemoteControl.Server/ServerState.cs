using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol;
using RemoteControl.Core.Security;
using RemoteControl.Core.Util;
using RemoteControl.Server.Config;

namespace RemoteControl.Server;

/// <summary>
/// Долговременное состояние сервера: настройки, политика доступа и ключевые сертификаты
/// (собственный УЦ + сертификат сервера). Все секреты на диске защищены DPAPI (machine scope).
/// </summary>
public sealed class ServerState : IDisposable
{
    private ServerState()
    {
    }

    public required ServerConfig Config { get; init; }
    public required AuthPolicy Auth { get; init; }
    public required X509Certificate2 CaCertificate { get; init; }
    public required X509Certificate2 ServerCertificate { get; init; }

    /// <summary>Пароль администратора, созданный при первой инициализации (показывается один раз).</summary>
    public string? InitialAdminPassword { get; private set; }

    /// <summary>Создан ли сервер этим вызовом (первый запуск).</summary>
    public bool WasCreated { get; private set; }

    public static ServerState Load(bool createIfMissing = true)
    {
        RcPaths.EnsureServerLayout();

        var config = LoadOrCreateConfig(createIfMissing, out var configCreated);
        var (ca, server) = LoadOrCreateCertificates(config, createIfMissing, out var certsCreated);
        var (auth, initialPassword, authCreated) = LoadOrCreateAuthPolicy(createIfMissing);

        var state = new ServerState
        {
            Config = config,
            Auth = auth,
            CaCertificate = ca,
            ServerCertificate = server,
            InitialAdminPassword = initialPassword,
        };
        state.WasCreated = configCreated || certsCreated || authCreated;

        state.ApplyCertificateDefaults();
        if (state.WasCreated)
        {
            state.Save();
        }

        return state;
    }

    private static ServerConfig LoadOrCreateConfig(bool createIfMissing, out bool created)
    {
        created = false;
        try
        {
            if (File.Exists(RcPaths.ServerConfigFile))
            {
                var config = ServerConfig.Deserialize(File.ReadAllText(RcPaths.ServerConfigFile, Encoding.UTF8));
                if (config is not null)
                {
                    config.Normalize();
                    return config;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось прочитать {RcPaths.ServerConfigFile}: {ex.Message}. Использую значения по умолчанию.",
                nameof(ServerState));
        }

        if (!createIfMissing)
        {
            throw new FileNotFoundException("Конфигурация сервера не создана.", RcPaths.ServerConfigFile);
        }

        created = true;
        var fresh = new ServerConfig();
        fresh.HostNames.Add(Environment.MachineName);
        var addresses = GetLocalAddresses();
        fresh.HostNames.AddRange(addresses);
        fresh.Normalize();
        return fresh;
    }

    private static (X509Certificate2 Ca, X509Certificate2 Server) LoadOrCreateCertificates(ServerConfig config,
        bool createIfMissing, out bool created)
    {
        created = false;

        if (File.Exists(RcPaths.CaPfxFile) && File.Exists(RcPaths.ServerPfxFile))
        {
            try
            {
                var caPassword = ReadSecret(RcPaths.CaSecretFile);
                var serverPassword = ReadSecret(RcPaths.ServerSecretFile);
                var ca = CertificateFactory.LoadPfxForTls(File.ReadAllBytes(RcPaths.CaPfxFile), caPassword,
                    machineKeySet: true);
                var server = CertificateFactory.LoadPfxForTls(File.ReadAllBytes(RcPaths.ServerPfxFile),
                    serverPassword, machineKeySet: true);
                Log.Info($"Загружены сертификаты: УЦ {CertificateFactory.Thumbprint(ca)[..16]}…, " +
                         $"сервер {CertificateFactory.Thumbprint(server)[..16]}…", nameof(ServerState));
                return (ca, server);
            }
            catch (Exception ex)
            {
                if (!createIfMissing)
                {
                    throw new InvalidOperationException("Не удалось загрузить сертификаты сервера: " + ex.Message, ex);
                }

                Log.Error($"Сертификаты повреждены ({ex.Message}), выпускаю новые.", nameof(ServerState));
            }
        }

        if (!createIfMissing)
        {
            throw new FileNotFoundException("Сертификаты сервера не созданы.", RcPaths.CaPfxFile);
        }

        created = true;
        var options = new CertificateOptions();
        var rootName = $"{config.ServerName} RemoteControl Root CA";
        var caCertificate = CertificateFactory.CreateRootAuthority(rootName, options);

        var hosts = new List<string>(config.HostNames) { config.ServerName, Environment.MachineName };
        var serverCertificate = CertificateFactory.CreateServerCertificate(caCertificate, hosts, options,
            $"{config.ServerName} RemoteControl Server");

        SaveCertificate(caCertificate, RcPaths.CaPfxFile, RcPaths.CaSecretFile);
        SaveCertificate(serverCertificate, RcPaths.ServerPfxFile, RcPaths.ServerSecretFile);
        File.WriteAllText(RcPaths.ServerCertPemFile, CertificateFactory.ExportPem(caCertificate), new UTF8Encoding(false));

        Log.Info($"Выпущен корневой УЦ «{rootName}» и сертификат сервера " +
                 $"(SAN: {string.Join(", ", hosts.Distinct())}).", nameof(ServerState));

        return (caCertificate, serverCertificate);
    }

    private static (AuthPolicy Policy, string? InitialPassword, bool Created) LoadOrCreateAuthPolicy(bool createIfMissing)
    {
        try
        {
            if (File.Exists(RcPaths.ServerAuthFile))
            {
                var policy = System.Text.Json.JsonSerializer.Deserialize<AuthPolicy>(
                    File.ReadAllText(RcPaths.ServerAuthFile, Encoding.UTF8), RcJson.Options);
                if (policy is not null)
                {
                    return (policy, null, false);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось прочитать {RcPaths.ServerAuthFile}: {ex.Message}", nameof(ServerState));
        }

        if (!createIfMissing)
        {
            throw new FileNotFoundException("Политика доступа не создана.", RcPaths.ServerAuthFile);
        }

        var fresh = AuthPolicy.CreateDefault();
        return (fresh, fresh.InitialAdminPassword, true);
    }

    /// <summary>Согласование флагов сертификата клиента и политики.</summary>
    private void ApplyCertificateDefaults()
    {
        if (Auth.RequireCertificate)
        {
            Config.RequireClientCertificate = true;
        }

        if (!Auth.AllowKeyFileAuth && Auth.AllowPasswordAuth && !Auth.RequireCertificate)
        {
            // Чистый вход по паролю: клиент может не иметь сертификата.
            Config.RequireClientCertificate = false;
        }
    }

    public void Save()
    {
        try
        {
            RcPaths.EnsureServerLayout();
            Config.Normalize();
            File.WriteAllText(RcPaths.ServerConfigFile, ServerConfig.Serialize(Config), new UTF8Encoding(false));
            File.WriteAllText(RcPaths.ServerAuthFile,
                System.Text.Json.JsonSerializer.Serialize(Auth, RcJson.Options), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Error($"Не удалось сохранить конфигурацию: {ex.Message}", nameof(ServerState));
        }
    }

    public void ReloadPolicy()
    {
        try
        {
            if (!File.Exists(RcPaths.ServerAuthFile))
            {
                return;
            }

            var policy = System.Text.Json.JsonSerializer.Deserialize<AuthPolicy>(
                File.ReadAllText(RcPaths.ServerAuthFile, Encoding.UTF8), RcJson.Options);
            if (policy is not null)
            {
                Auth.Users = policy.Users;
                Auth.RevokedThumbprints = policy.RevokedThumbprints;
                Auth.AllowedClientIds = policy.AllowedClientIds;
                Auth.AllowPasswordAuth = policy.AllowPasswordAuth;
                Auth.AllowKeyFileAuth = policy.AllowKeyFileAuth;
                Auth.RequireCertificate = policy.RequireCertificate;
                Auth.MaxPermissions = policy.MaxPermissions;
                Auth.MaxConnections = policy.MaxConnections;
                Auth.MaxFailedAttempts = policy.MaxFailedAttempts;
                Auth.LockoutMinutes = policy.LockoutMinutes;
                Log.Info("Политика доступа перезагружена.", nameof(ServerState));
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Перезагрузка политики: {ex.Message}", nameof(ServerState));
        }
    }

    /// <summary>Выпуск клиентского сертификата и файла-ключа для передачи администратору.</summary>
    public (X509Certificate2 Certificate, KeyFileEnvelope Envelope) IssueClientKey(string displayName,
        Permissions permissions, string? comment, DateTimeOffset? expires, string serverHost)
    {
        var clientId = "client-" + Guid.NewGuid().ToString("N")[..12];
        var data = CertificateFactory.CreateClientCertificate(CaCertificate, clientId, displayName,
            permissions & Auth.MaxPermissions);

        var envelope = KeyFile.Build(CaCertificate, data.Certificate, clientId, displayName,
            permissions & Auth.MaxPermissions, serverHost, Config.Port, Config.ServerName, ServerCertificate,
            comment, expires, Config.DefaultQuality);

        return (data.Certificate, envelope);
    }

    private static void SaveCertificate(X509Certificate2 certificate, string pfxPath, string secretPath)
    {
        var password = PasswordHasher.Generate(32);
        var pfx = CertificateFactory.ExportPfx(certificate, password);
        File.WriteAllBytes(pfxPath, pfx);

        var secret = Dpapi.Protect(Encoding.UTF8.GetBytes(password), machineScope: true);
        File.WriteAllBytes(secretPath, secret);
        TryRestrictAcl(pfxPath);
        TryRestrictAcl(secretPath);
    }

    private static string ReadSecret(string secretPath)
    {
        if (!File.Exists(secretPath))
        {
            return string.Empty;
        }

        var raw = File.ReadAllBytes(secretPath);
        if (Dpapi.TryUnprotect(raw, out var plain, machineScope: true))
        {
            return Encoding.UTF8.GetString(plain);
        }

        throw new InvalidOperationException($"Не удалось расшифровать секрет {secretPath} (другой компьютер или пользователь?).");
    }

    private static void TryRestrictAcl(string path)
    {
        try
        {
            var security = new System.Security.AccessControl.FileSecurity();
            var system = new System.Security.Principal.SecurityIdentifier(
                System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
            var admins = new System.Security.Principal.SecurityIdentifier(
                System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);

            security.SetOwner(system);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(system,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(admins,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
        }
        catch
        {
            // ACL — дополнительная защита; каталог %ProgramData%\RemoteControl уже ограничен
        }
    }

    public static List<string> GetLocalAddresses()
    {
        var result = new List<string>();
        try
        {
            foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
            {
                if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    result.Add(address.ToString());
                }
            }
        }
        catch
        {
            // ignore
        }

        return result;
    }

    public void Dispose()
    {
        CaCertificate.Dispose();
        ServerCertificate.Dispose();
    }
}
