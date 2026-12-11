namespace RemoteControl.Core.Util;

/// <summary>Стандартные расположения файлов сервера и клиента.</summary>
public static class RcPaths
{
    public const int DefaultPort = 7443;

    private static string? _serverRootOverride;
    private static string? _clientRootOverride;

    /// <summary>Переопределение каталога сервера (используется при тестах и переносимой установке).</summary>
    public static void OverrideServerRoot(string? path) => _serverRootOverride = path;

    public static void OverrideClientRoot(string? path) => _clientRootOverride = path;

    // ---------------------------------------------------------------- сервер

    /// <summary>%ProgramData%\RemoteControl — доступ только у SYSTEM и администраторов.</summary>
    public static string ServerRoot => _serverRootOverride
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteControl");

    public static string ServerConfigFile => Path.Combine(ServerRoot, "server.json");
    public static string ServerAuthFile => Path.Combine(ServerRoot, "auth.json");
    public static string ServerSessionsFile => Path.Combine(ServerRoot, "sessions.json");
    public static string ServerLogDirectory => Path.Combine(ServerRoot, "logs");

    /// <summary>Сертификат сервера: самоподписанный, создаётся автоматически.</summary>
    public static string ServerCertDirectory => Path.Combine(ServerRoot, "certs");

    public static string ServerPfxFile => Path.Combine(ServerCertDirectory, "server.pfx");
    public static string ServerSecretFile => Path.Combine(ServerCertDirectory, "server.secret");

    /// <summary>Файлы-ключи: любой файл 32…256 байт в этом каталоге — действительный ключ.</summary>
    public static string ServerKeysDirectory => Path.Combine(ServerRoot, "keys");

    public static string AgentPipeNamePrefix => "RemoteControl.Agent";

    // ---------------------------------------------------------------- клиент

    /// <summary>%AppData%\RemoteControl — профили сеансов и журналы.</summary>
    public static string ClientRoot => _clientRootOverride
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteControl");

    public static string ClientSessionsFile => Path.Combine(ClientRoot, "sessions.json");
    public static string ClientSettingsFile => Path.Combine(ClientRoot, "settings.json");
    public static string ClientLogDirectory => Path.Combine(ClientRoot, "logs");

    // ---------------------------------------------------------------- общие

    public static bool EnsureDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool EnsureServerLayout() =>
        EnsureDirectory(ServerRoot) &&
        EnsureDirectory(ServerLogDirectory) &&
        EnsureDirectory(ServerCertDirectory) &&
        EnsureDirectory(ServerKeysDirectory);

    public static bool EnsureClientLayout() =>
        EnsureDirectory(ClientRoot) &&
        EnsureDirectory(ClientLogDirectory);

    public static string Describe(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }
}
