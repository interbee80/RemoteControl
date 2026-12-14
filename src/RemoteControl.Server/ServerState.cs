using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Security;
using RemoteControl.Core.Util;
using RemoteControl.Server.Config;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Server;

/// <summary>
/// Долговременное состояние сервера: настройки, политика доступа и самоподписанный
/// сертификат для TLS. Секреты на диске защищены DPAPI (machine scope).
/// </summary>
public sealed class ServerState : IDisposable
{
    private ServerState()
    {
    }

    public required ServerConfig Config { get; init; }
    public required AuthPolicy Auth { get; init; }
    public required X509Certificate2 ServerCertificate { get; init; }

    /// <summary>Пароль, созданный при первой инициализации (показывается один раз).</summary>
    public string? InitialPassword { get; private set; }

    /// <summary>Каталог файлов-ключей сервера.</summary>
    public KeyFileStore KeyFiles => Auth.KeyFiles;

    /// <summary>Создан ли сервер этим вызовом (первый запуск).</summary>
    public bool WasCreated { get; private set; }

    public static ServerState Load(bool createIfMissing = true)
    {
        RcPaths.EnsureServerLayout();

        var config = LoadOrCreateConfig(createIfMissing, out var configCreated);
        var (auth, initialPassword, authCreated) = LoadOrCreateAuthPolicy(createIfMissing);
        var (serverCertificate, certsCreated) = LoadOrCreateServerCertificate(config, createIfMissing);

        var state = new ServerState
        {
            Config = config,
            Auth = auth,
            ServerCertificate = serverCertificate,
            InitialPassword = initialPassword,
        };
        state.WasCreated = configCreated || authCreated || certsCreated;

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

    private static (X509Certificate2 Certificate, bool Created) LoadOrCreateServerCertificate(ServerConfig config,
        bool createIfMissing)
    {
        if (File.Exists(RcPaths.ServerPfxFile))
        {
            try
            {
                var password = ReadSecret(RcPaths.ServerSecretFile);
                var certificate = CertificateFactory.LoadPfxForTls(File.ReadAllBytes(RcPaths.ServerPfxFile),
                    password, machineKeySet: true);
                Log.Info($"Загружен сертификат сервера {CertificateFactory.Thumbprint(certificate)[..16]}…",
                    nameof(ServerState));
                return (certificate, false);
            }
            catch (Exception ex)
            {
                if (!createIfMissing)
                {
                    throw new InvalidOperationException("Не удалось загрузить сертификат сервера: " + ex.Message, ex);
                }

                Log.Error($"Сертификат повреждён ({ex.Message}), создаю новый.", nameof(ServerState));
            }
        }

        if (!createIfMissing)
        {
            throw new FileNotFoundException("Сертификат сервера не создан.", RcPaths.ServerPfxFile);
        }

        var hosts = new List<string>(config.HostNames) { config.ServerName, Environment.MachineName };
        var options = new CertificateOptions();
        var serverCertificate = CertificateFactory.CreateSelfSignedServer(
            $"{config.ServerName} RemoteControl Server", hosts.Distinct(), options);
        SaveServerCertificate(serverCertificate);
        serverCertificate.Dispose();

        // Перечитываем сертификат из файла так же, как это будет при следующих запусках:
        // у только что созданного экземпляра ключ эфемерный, а SChannel такие не принимает.
        var savedPassword = ReadSecret(RcPaths.ServerSecretFile);
        var forTls = CertificateFactory.LoadPfxForTls(File.ReadAllBytes(RcPaths.ServerPfxFile), savedPassword,
            machineKeySet: true);

        Log.Info($"Создан самоподписанный сертификат сервера (SAN: {string.Join(", ", hosts.Distinct())}).",
            nameof(ServerState));

        return (forTls, true);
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
                    // Политика из прежней версии (или правленный вручную auth.json) может быть
                    // без пароля сервера — тогда вход по паролю просто не работал бы.
                    if (policy.AllowServerPassword && !policy.HasServerPassword)
                    {
                        var generated = PasswordHasher.Generate(20);
                        policy.SetServerPassword(generated);
                        Log.Warn($"Пароль сервера не был задан — создан новый: {generated}. " +
                                 "Смените его командой --set-password.", nameof(ServerState));
                        return (policy, generated, true);
                    }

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
        return (fresh, fresh.InitialPassword, true);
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

    /// <summary>Перечитать политику доступа (пароль, разрешённые способы входа) без перезапуска.</summary>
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
            if (policy is null)
            {
                return;
            }

            Auth.ServerPasswordHash = policy.ServerPasswordHash;
            Auth.AllowServerPassword = policy.AllowServerPassword;
            Auth.AllowKeyFile = policy.AllowKeyFile;
            Auth.AllowWindowsAccount = policy.AllowWindowsAccount;
            Auth.MaxPermissions = policy.MaxPermissions;
            Auth.MaxConnections = policy.MaxConnections;
            Auth.MaxFailedAttempts = policy.MaxFailedAttempts;
            Auth.LockoutMinutes = policy.LockoutMinutes;
            Auth.AllowWhenNoInteractiveUser = policy.AllowWhenNoInteractiveUser;
            Log.Info("Политика доступа перезагружена.", nameof(ServerState));
        }
        catch (Exception ex)
        {
            Log.Warn($"Перезагрузка политики: {ex.Message}", nameof(ServerState));
        }
    }

    private static void SaveServerCertificate(X509Certificate2 certificate)
    {
        var password = PasswordHasher.Generate(32);
        File.WriteAllBytes(RcPaths.ServerPfxFile, CertificateFactory.ExportPfx(certificate, password));

        var secret = Dpapi.Protect(Encoding.UTF8.GetBytes(password), machineScope: true);
        File.WriteAllBytes(RcPaths.ServerSecretFile, secret);
        TryRestrictAcl(RcPaths.ServerPfxFile);
        TryRestrictAcl(RcPaths.ServerSecretFile);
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

    public void Dispose() => ServerCertificate.Dispose();
}
