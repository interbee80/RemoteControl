using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RemoteControl.Core.Security;

/// <summary>Параметры сертификата сервера.</summary>
public sealed class CertificateOptions
{
    public int KeySizeBits { get; set; } = 3072;

    public int ValidityDays { get; set; } = 1825;

    public string Organization { get; set; } = "RemoteControl";
}

/// <summary>
/// Сертификат сервера для TLS. Удостоверяющего центра больше нет: сервер сам создаёт
/// один самоподписанный сертификат для шифрования канала, клиент его не проверяет
/// (личность доказывает сам сервер — паролем, файлом-ключом или учётной записью ПК).
/// </summary>
public static class CertificateFactory
{
    private const string OidServerAuth = "1.3.6.1.5.5.7.3.1";

    /// <summary>
    /// Создать самоподписанный сертификат сервера. <paramref name="hostNames"/> попадают
    /// в SAN — на всякий случай, для инструментов, которые всё же смотрят на имя.
    /// </summary>
    public static X509Certificate2 CreateSelfSignedServer(string commonName, IEnumerable<string> hostNames,
        CertificateOptions? options = null)
    {
        options ??= new CertificateOptions();
        using var rsa = RSA.Create(options.KeySizeBits);
        var request = new CertificateRequest(
            new X500DistinguishedName($"CN={Escape(commonName)}, O={Escape(options.Organization)}"), rsa,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(OidServerAuth)], false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("remotecontrol.local");
        san.AddDnsName(Environment.MachineName);
        san.AddIpAddress(System.Net.IPAddress.Loopback);
        foreach (var host in hostNames.Take(16))
        {
            if (System.Net.IPAddress.TryParse(host, out var ip))
            {
                san.AddIpAddress(ip);
            }
            else if (!string.IsNullOrWhiteSpace(host))
            {
                san.AddDnsName(host);
            }
        }

        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(options.ValidityDays));

        // Пересоздаём через PFX, чтобы гарантированно получить экспортируемый приватный ключ.
        return Reload(certificate.Export(X509ContentType.Pfx), null);
    }

    public static string Thumbprint(X509Certificate2 certificate) => certificate.Thumbprint.ToUpperInvariant();

    public static byte[] ExportPfx(X509Certificate2 certificate, string? password)
        => certificate.Export(X509ContentType.Pfx, password ?? string.Empty);

    /// <summary>
    /// Загрузка PKCS#12 с эфемерным ключом: приватный ключ живёт только в памяти и не попадает
    /// в хранилище ключей пользователя (важно для службы).
    /// </summary>
    public static X509Certificate2 LoadPfx(byte[] pfx, string? password, bool machineKeySet = false)
    {
        var passwordText = password ?? string.Empty;

        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, passwordText,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (CryptographicException) when (!machineKeySet)
        {
            // Некоторые провайдеры не поддерживают эфемерные ключи — используем ключ профиля.
            return X509CertificateLoader.LoadPkcs12(pfx, passwordText,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet |
                X509KeyStorageFlags.PersistKeySet);
        }
        catch (CryptographicException)
        {
            return X509CertificateLoader.LoadPkcs12(pfx, passwordText,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.MachineKeySet |
                X509KeyStorageFlags.PersistKeySet);
        }
    }

    private static X509Certificate2 Reload(byte[] pfx, string? password) => LoadPfx(pfx, password);

    /// <summary>
    /// Загрузка сертификата для TLS. SChannel (в отличие от криптографических операций) не умеет
    /// работать с эфемерными ключами — выдаёт SEC_E_NO_CREDENTIALS, поэтому ключ размещается
    /// в хранилище ключей Windows. Если машинное хранилище недоступно (нет прав), берём
    /// пользовательское: главное — ключ должен быть не эфемерным.
    /// </summary>
    public static X509Certificate2 LoadPfxForTls(byte[] pfx, string? password, bool machineKeySet = false)
    {
        var passwordText = password ?? string.Empty;
        var userFlags = X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet;

        if (!machineKeySet)
        {
            return X509CertificateLoader.LoadPkcs12(pfx, passwordText, userFlags);
        }

        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, passwordText,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.MachineKeySet);
        }
        catch (CryptographicException)
        {
            // Нет прав на машинное хранилище ключей — работаем через пользовательское.
            return X509CertificateLoader.LoadPkcs12(pfx, passwordText, userFlags);
        }
    }

    /// <summary>Проверка, доступно ли хранилище ключей для TLS (иначе сертификаты читаются, но TLS не работает).</summary>
    public static bool TryProbeKeyStorage(out string error)
    {
        error = string.Empty;
        try
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(new X500DistinguishedName("CN=probe"), rsa,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(1));
            using var loaded = LoadPfxForTls(certificate.Export(X509ContentType.Pfx), null);
            return loaded.HasPrivateKey;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string Escape(string value) => value.Replace(",", "\\,").Replace("+", "\\+").Replace("\"", "\\\"");
}
