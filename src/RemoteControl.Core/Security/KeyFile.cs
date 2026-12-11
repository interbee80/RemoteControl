using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Serialization;
using RemoteControl.Core.Protocol;

namespace RemoteControl.Core.Security;

/// <summary>
/// Содержимое файла-ключа .rckey — основного способа входа в RemoteControl.
/// Файл-ключ = «сертификат + секрет + параметры подключения в одном файле»:
///   • клиентский сертификат (PKCS#12, зашифрован паролем файла-ключа);
///   • корневой сертификат УЦ сервера для проверки подлинности сервера;
///   • закреплённый отпечаток сертификата сервера (pinning);
///   • права сеанса, выданные администратором;
///   • подпись УЦ, чтобы клиент мог убедиться, что файл выпущен именно сервером.
/// </summary>
public sealed class KeyFileEnvelope
{
    public const string FormatName = "rckey";
    public const int FormatVersion = 1;

    public string Format { get; set; } = FormatName;
    public int Version { get; set; } = FormatVersion;
    public string KeyId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Comment { get; set; }
    public string? IssuedBy { get; set; }
    public string CreatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
    public string? ExpiresUtc { get; set; }

    public string ServerHost { get; set; } = string.Empty;
    public int ServerPort { get; set; } = Util.RcPaths.DefaultPort;
    public string ServerName { get; set; } = string.Empty;
    public string ServerCertThumbprint { get; set; } = string.Empty;
    public string CaCertificatePem { get; set; } = string.Empty;

    /// <summary>PKCS#12 клиентского сертификата с приватным ключом (base64).</summary>
    public string ClientCertificatePfxBase64 { get; set; } = string.Empty;
    public string ClientCertificateThumbprint { get; set; } = string.Empty;

    public Permissions Permissions { get; set; } = Permissions.Operator;

    /// <summary>Подпись УЦ (base64) над канонической формой файла без этого поля.</summary>
    public string? SignatureBase64 { get; set; }

    /// <summary>Необязательные предустановки качества/звука, применяемые при создании сеанса.</summary>
    public QualityProfileDto? Quality { get; set; }

    [JsonIgnore]
    public bool IsExpired =>
        DateTime.TryParse(ExpiresUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var expires) &&
        expires.ToUniversalTime() < DateTime.UtcNow;

    /// <summary>Сколько осталось до истечения. Вычисляемое свойство — в JSON не попадает.</summary>
    [JsonIgnore]
    public TimeSpan? Remaining =>
        DateTime.TryParse(ExpiresUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var expires)
            ? expires.ToUniversalTime() - DateTime.UtcNow
            : null;
}

/// <summary>Разобранный файл-ключ: оболочка + загруженные сертификаты.</summary>
public sealed class ImportedKey : IDisposable
{
    public required KeyFileEnvelope Envelope { get; init; }
    public required X509Certificate2 ClientCertificate { get; init; }
    public required X509Certificate2 CaCertificate { get; init; }
    public bool SignatureValid { get; init; }

    /// <summary>Отпечаток клиентского сертификата, закреплённый сервером.</summary>
    public string ClientThumbprint => CertificateFactory.Thumbprint(ClientCertificate);

    public void Dispose() => ClientCertificate.Dispose();
}

/// <summary>Создание, чтение и проверка файлов-ключей.</summary>
public static class KeyFile
{
    public static KeyFileEnvelope Build(X509Certificate2 ca, X509Certificate2 serverCertificate, ImportedKey clientKey,
        string serverHost, int serverPort, string serverName, string? comment, DateTimeOffset? expires,
        QualityProfileDto? quality = null)
        => Build(ca, clientKey.ClientCertificate, clientKey.Envelope.KeyId, clientKey.Envelope.DisplayName,
            clientKey.Envelope.Permissions, serverHost, serverPort, serverName, serverCertificate, comment, expires,
            quality);

    public static KeyFileEnvelope Build(X509Certificate2 ca, X509Certificate2 clientCertificate, string keyId,
        string displayName, Permissions permissions, string serverHost, int serverPort, string serverName,
        X509Certificate2 serverCertificate, string? comment, DateTimeOffset? expires,
        QualityProfileDto? quality = null)
    {
        var envelope = new KeyFileEnvelope
        {
            KeyId = keyId,
            DisplayName = displayName,
            Comment = comment,
            IssuedBy = Environment.MachineName,
            CreatedUtc = DateTime.UtcNow.ToString("O"),
            ExpiresUtc = expires?.ToUniversalTime().ToString("O"),
            ServerHost = serverHost,
            ServerPort = serverPort,
            ServerName = serverName,
            ServerCertThumbprint = CertificateFactory.Thumbprint(serverCertificate),
            CaCertificatePem = CertificateFactory.ExportPem(ca),
            ClientCertificatePfxBase64 = Convert.ToBase64String(
                CertificateFactory.ExportPfx(clientCertificate, string.Empty)),
            ClientCertificateThumbprint = CertificateFactory.Thumbprint(clientCertificate),
            Permissions = permissions,
            Quality = quality,
        };

        Sign(envelope, ca);
        return envelope;
    }

    /// <summary>Упаковка клиентского сертификата в файл-ключ с паролем на приватный ключ.</summary>
    public static void SetClientCertificate(KeyFileEnvelope envelope, X509Certificate2 clientCertificate,
        string? pfxPassword, X509Certificate2 ca)
    {
        envelope.ClientCertificatePfxBase64 = Convert.ToBase64String(
            CertificateFactory.ExportPfx(clientCertificate, pfxPassword ?? string.Empty));
        envelope.ClientCertificateThumbprint = CertificateFactory.Thumbprint(clientCertificate);
        Sign(envelope, ca);
    }

    public static void Sign(KeyFileEnvelope envelope, X509Certificate2 ca)
    {
        var signature = CertificateFactory.SignData(ca, CanonicalBytes(envelope));
        envelope.SignatureBase64 = Convert.ToBase64String(signature);
    }

    /// <summary>Каноническая форма: JSON с обнулённой подписью.</summary>
    public static byte[] CanonicalBytes(KeyFileEnvelope envelope)
    {
        var saved = envelope.SignatureBase64;
        envelope.SignatureBase64 = null;
        try
        {
            return RcJson.Serialize(envelope);
        }
        finally
        {
            envelope.SignatureBase64 = saved;
        }
    }

    public static string Serialize(KeyFileEnvelope envelope)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# RemoteControl key file (.rckey).");
        sb.AppendLine("# Содержит клиентский сертификат и закрытый ключ — храните как пароль!");
        sb.AppendLine("# Создан: " + envelope.CreatedUtc);
        sb.AppendLine("# Сервер: " + envelope.ServerHost + ":" + envelope.ServerPort);
        sb.AppendLine("# Права: " + envelope.Permissions);
        sb.AppendLine(RcJson.Serialize(envelope).Pipe(System.Text.Encoding.UTF8.GetString));
        return sb.ToString();
    }

    public static KeyFileEnvelope Parse(string text)
    {
        var start = text.IndexOf('{');
        if (start < 0)
        {
            throw new FormatException("Файл-ключ не содержит JSON.");
        }

        KeyFileEnvelope? envelope;
        try
        {
            envelope = RcJson.Deserialize<KeyFileEnvelope>(System.Text.Encoding.UTF8.GetBytes(text[start..]));
        }
        catch (Exception ex)
        {
            throw new FormatException("Не удалось разобрать файл-ключ: " + ex.Message, ex);
        }

        if (envelope is null || !string.Equals(envelope.Format, KeyFileEnvelope.FormatName, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("Это не файл-ключ RemoteControl (.rckey).");
        }

        if (envelope.Version > KeyFileEnvelope.FormatVersion)
        {
            throw new FormatException(
                $"Версия файла-ключа {envelope.Version} новее поддерживаемой {KeyFileEnvelope.FormatVersion}. Обновите клиент.");
        }

        return envelope;
    }

    public static KeyFileEnvelope Load(string path) => Parse(File.ReadAllText(path, Encoding.UTF8));

    public static void Save(KeyFileEnvelope envelope, string path)
    {
        Util.RcPaths.EnsureDirectory(Path.GetDirectoryName(path) ?? ".");

        // BOM: файл читают и Windows-инструменты (PowerShell 5.1, «Блокнот»),
        // которые без метки интерпретируют комментарии как ANSI.
        File.WriteAllText(path, Serialize(envelope), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        TryHardenAcl(path);
    }

    /// <summary>Открывает файл-ключ: проверяет подпись УЦ и расшифровывает клиентский сертификат.</summary>
    public static ImportedKey Open(KeyFileEnvelope envelope, string? pfxPassword, bool requireSignature = true)
    {
        X509Certificate2 ca;
        try
        {
            ca = CertificateFactory.ImportPem(envelope.CaCertificatePem);
        }
        catch (Exception ex)
        {
            throw new FormatException("Повреждён сертификат УЦ внутри файла-ключа: " + ex.Message, ex);
        }

        var signatureValid = false;
        if (!string.IsNullOrEmpty(envelope.SignatureBase64))
        {
            try
            {
                signatureValid = CertificateFactory.VerifySignature(ca,
                    CanonicalBytes(envelope), Convert.FromBase64String(envelope.SignatureBase64));
            }
            catch
            {
                signatureValid = false;
            }
        }

        if (requireSignature && !signatureValid)
        {
            ca.Dispose();
            throw new FormatException("Подпись файла-ключа недействительна: файл изменён или выпущен другим сервером.");
        }

        X509Certificate2 client;
        try
        {
            // Для TLS нужен ключ в контейнере, иначе SChannel вернёт SEC_E_NO_CREDENTIALS.
            client = CertificateFactory.LoadPfxForTls(Convert.FromBase64String(envelope.ClientCertificatePfxBase64),
                pfxPassword);
        }
        catch (Exception ex)
        {
            ca.Dispose();
            throw new FormatException(
                "Не удалось открыть клиентский сертификат (неверный пароль файла-ключа?): " + ex.Message, ex);
        }

        return new ImportedKey
        {
            Envelope = envelope,
            ClientCertificate = client,
            CaCertificate = ca,
            SignatureValid = signatureValid,
        };
    }

    /// <summary>Проверяет, соответствует ли пароль приватному ключу, без исключений.</summary>
    public static bool TryOpen(KeyFileEnvelope envelope, string? pfxPassword, out ImportedKey? key, out string error)
    {
        try
        {
            key = Open(envelope, pfxPassword, requireSignature: false);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            key = null;
            error = ex.Message;
            return false;
        }
    }

    private static void TryHardenAcl(string path)
    {
        try
        {
            var security = new System.Security.AccessControl.FileSecurity();
            var currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            if (currentUser is null)
            {
                return;
            }

            security.SetOwner(currentUser);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(currentUser,
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
            new System.IO.FileInfo(path).SetAccessControl(security);
        }
        catch
        {
            // ACL — не критично: файл всё равно защищён правами каталога
        }
    }
}

internal static class StringPipeExtensions
{
    public static TResult Pipe<T, TResult>(this T value, Func<T, TResult> transform) => transform(value);
}
