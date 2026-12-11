using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RemoteControl.Core.Security;

/// <summary>Параметры выпуска сертификатов.</summary>
public sealed class CertificateOptions
{
    public int CaKeySizeBits { get; set; } = 4096;
    public int LeafKeySizeBits { get; set; } = 3072;
    public int CaValidityDays { get; set; } = 3650;
    public int ServerValidityDays { get; set; } = 1825;
    public int ClientValidityDays { get; set; } = 730;
    public string Organization { get; set; } = "RemoteControl";
}

public sealed class ClientCertificateData
{
    public required X509Certificate2 Certificate { get; init; }
    public required string ClientId { get; init; }
    public required string DisplayName { get; init; }
    public Protocol.Permissions Permissions { get; init; }
}

/// <summary>
/// Выпуск и проверка сертификатов инфраструктуры RemoteControl:
/// собственный корневой УЦ (CA) → сертификат сервера и клиентские сертификаты.
/// Ничего не пишется в хранилище сертификатов Windows — всё живёт в файлах под контролем ACL.
/// </summary>
public static class CertificateFactory
{
    /// <summary>OID расширения с идентификатором клиента.</summary>
    public const string OidClientId = "1.3.6.1.4.1.55555.1.1";

    /// <summary>OID расширения с маской прав (int32, little-endian).</summary>
    public const string OidClientPermissions = "1.3.6.1.4.1.55555.1.2";

    /// <summary>OID расширения с отпечатком сертификата сервера, закреплённым в файле-ключе.</summary>
    public const string OidServerPin = "1.3.6.1.4.1.55555.1.3";

    private const string OidServerAuth = "1.3.6.1.5.5.7.3.1";
    private const string OidClientAuth = "1.3.6.1.5.5.7.3.2";

    // ---------------------------------------------------------------- корневой УЦ

    public static X509Certificate2 CreateRootAuthority(string commonName, CertificateOptions? options = null)
    {
        options ??= new CertificateOptions();
        using var rsa = RSA.Create(options.CaKeySizeBits);
        var subject = new X500DistinguishedName($"CN={Escape(commonName)}, O={Escape(options.Organization)}, OU=RemoteControl CA");

        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(options.CaValidityDays));

        // Пересоздаём через PFX, чтобы гарантированно получить экспортируемый приватный ключ.
        return Reload(certificate.Export(X509ContentType.Pfx), null);
    }

    // ---------------------------------------------------------------- сертификат сервера

    public static X509Certificate2 CreateServerCertificate(X509Certificate2 ca, IEnumerable<string> hostNames,
        CertificateOptions? options = null, string commonName = "RemoteControl Server")
    {
        options ??= new CertificateOptions();
        using var rsa = RSA.Create(options.LeafKeySizeBits);
        var subject = new X500DistinguishedName($"CN={Escape(commonName)}, O={Escape(options.Organization)}, OU=RemoteControl");

        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(OidServerAuth)], false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("remotecontrol.local");
        san.AddDnsName(Environment.MachineName);
        san.AddDnsName("localhost");
        var added = 0;
        foreach (var host in hostNames)
        {
            if (string.IsNullOrWhiteSpace(host) || added >= 32)
            {
                continue;
            }

            if (System.Net.IPAddress.TryParse(host, out var ip))
            {
                san.AddIpAddress(ip);
            }
            else
            {
                san.AddDnsName(host);
            }

            added++;
        }

        san.AddIpAddress(System.Net.IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var issued = request.Create(ca, DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(options.ServerValidityDays), serial);
        using var withKey = issued.CopyWithPrivateKey(rsa);
        return Reload(withKey.Export(X509ContentType.Pfx), null);
    }

    // ---------------------------------------------------------------- клиентский сертификат

    public static ClientCertificateData CreateClientCertificate(X509Certificate2 ca, string clientId,
        string displayName, Protocol.Permissions permissions, CertificateOptions? options = null)
    {
        options ??= new CertificateOptions();
        using var rsa = RSA.Create(options.LeafKeySizeBits);
        var subject = new X500DistinguishedName(
            $"CN={Escape(displayName)}, O={Escape(options.Organization)}, OU=RemoteControl Client");

        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(OidClientAuth)], false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(new X509Extension(new Oid(OidClientId),
            Encoding.UTF8.GetBytes(clientId), false));
        request.CertificateExtensions.Add(new X509Extension(new Oid(OidClientPermissions),
            BitConverter.GetBytes((int)permissions), false));

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var issued = request.Create(ca, DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(options.ClientValidityDays), serial);
        using var withKey = issued.CopyWithPrivateKey(rsa);
        var reloaded = Reload(withKey.Export(X509ContentType.Pfx), null);

        return new ClientCertificateData
        {
            Certificate = reloaded,
            ClientId = clientId,
            DisplayName = displayName,
            Permissions = permissions,
        };
    }

    // ---------------------------------------------------------------- проверка

    /// <summary>Проверка цепочки клиентского сертификата относительно нашего УЦ и EKU clientAuth.</summary>
    public static bool ValidateClientChain(X509Certificate2 clientCertificate, X509Certificate2 ca,
        out string error)
    {
        error = string.Empty;
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(OidClientAuth));
            chain.ChainPolicy.DisableCertificateDownloads = true;

            if (chain.Build(clientCertificate))
            {
                return true;
            }

            error = string.Join("; ", chain.ChainStatus.Select(s => $"{s.Status}: {s.StatusInformation.Trim()}"));
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string? ReadClientId(X509Certificate2 certificate)
    {
        var extension = certificate.Extensions[OidClientId];
        return extension is null ? null : Encoding.UTF8.GetString(extension.RawData);
    }

    public static Protocol.Permissions ReadPermissions(X509Certificate2 certificate)
    {
        var extension = certificate.Extensions[OidClientPermissions];
        if (extension is null || extension.RawData.Length < 4)
        {
            return Protocol.Permissions.None;
        }

        return (Protocol.Permissions)BitConverter.ToInt32(extension.RawData, 0);
    }

    // ---------------------------------------------------------------- утилиты

    public static string Thumbprint(X509Certificate2 certificate) => certificate.Thumbprint.ToUpperInvariant();

    /// <summary>Устойчивое сравнение отпечатков (без учёта регистра, разделителей и пробелов).</summary>
    public static bool ThumbprintEquals(string? left, string? right)
    {
        var a = Normalize(left);
        var b = Normalize(right);
        return a.Length > 0 && a == b;
    }

    private static string Normalize(string? value)
        => string.IsNullOrEmpty(value)
            ? string.Empty
            : new string(value.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    public static byte[] ExportPfx(X509Certificate2 certificate, string? password)
        => certificate.Export(X509ContentType.Pfx, password ?? string.Empty);

    /// <summary>
    /// Загрузка PKCS#12. По умолчанию используется эфемерный ключ: приватный ключ живёт только
    /// в памяти и не попадает в хранилище ключей пользователя. Это и безопаснее, и не требует
    /// прав на запись в профиль (важно для службы).
    /// </summary>
    public static X509Certificate2 LoadPfx(byte[] pfx, string? password, bool machineKeySet = false)
    {
        var passwordText = password ?? string.Empty;

        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, passwordText,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (System.Security.Cryptography.CryptographicException) when (!machineKeySet)
        {
            // Некоторые провайдеры не поддерживают эфемерные ключи — используем ключ профиля.
            return X509CertificateLoader.LoadPkcs12(pfx, passwordText,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet |
                X509KeyStorageFlags.PersistKeySet);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return X509CertificateLoader.LoadPkcs12(pfx, passwordText,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.MachineKeySet |
                X509KeyStorageFlags.PersistKeySet);
        }
    }

    /// <summary>Перезагрузка сертификата через PFX для получения консистентного приватного ключа.</summary>
    private static X509Certificate2 Reload(byte[] pfx, string? password) => LoadPfx(pfx, password);

    /// <summary>
    /// Загрузка сертификата для использования в TLS. SChannel (в отличие от криптографических
    /// операций) не умеет работать с эфемерными ключами: выдаёт SEC_E_NO_CREDENTIALS.
    /// Поэтому ключ размещается во временном контейнере хранилища ключей (без PersistKeySet —
    /// контейнер удаляется при освобождении сертификата).
    /// </summary>
    public static X509Certificate2 LoadPfxForTls(byte[] pfx, string? password, bool machineKeySet = false)
    {
        var passwordText = password ?? string.Empty;
        var flags = X509KeyStorageFlags.Exportable |
                    (machineKeySet ? X509KeyStorageFlags.MachineKeySet : X509KeyStorageFlags.UserKeySet);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, passwordText, flags);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Нет доступа к хранилищу ключей (например, ограниченная среда):
            // возвращаем эфемерный ключ, чтобы сертификат хотя бы можно было прочитать.
            return LoadPfx(pfx, passwordText, machineKeySet);
        }
    }

    /// <summary>Проверка, доступно ли хранилище ключей для TLS (иначе сертификаты читаются, но TLS не работает).</summary>
    public static bool TryProbeKeyStorage(out string error)
    {
        error = string.Empty;
        try
        {
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var request = new CertificateRequest(new X500DistinguishedName("CN=probe"), rsa,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(1));
            var pfx = certificate.Export(X509ContentType.Pfx, string.Empty);
            using var loaded = X509CertificateLoader.LoadPkcs12(pfx, string.Empty,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
            return loaded.HasPrivateKey;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string ExportPem(X509Certificate2 certificate)
        => new string(PemEncoding.Write("CERTIFICATE", certificate.RawData));

    public static X509Certificate2 ImportPem(string pem)
    {
        if (!PemEncoding.TryFind(pem, out var fields))
        {
            throw new FormatException("В тексте нет PEM-блока CERTIFICATE.");
        }

        var der = Convert.FromBase64String(pem[fields.Base64Data]);
        return X509CertificateLoader.LoadCertificate(der);
    }

    public static byte[] SignData(X509Certificate2 ca, byte[] data)
    {
        using var rsa = ca.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("У сертификата УЦ нет приватного ключа RSA.");
        return rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    public static bool VerifySignature(X509Certificate2 ca, byte[] data, byte[] signature)
    {
        using var rsa = ca.GetRSAPublicKey();
        return rsa is not null && rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static string Escape(string value) => value.Replace(",", "\\,").Replace("+", "\\+").Replace("\"", "\\\"");

    /// <summary>Создать самоподписанный сертификат сервера без УЦ (аварийный режим, не рекомендуется).</summary>
    public static X509Certificate2 CreateSelfSignedServer(string commonName, IEnumerable<string> hostNames,
        CertificateOptions? options = null)
    {
        options ??= new CertificateOptions();
        using var rsa = RSA.Create(options.LeafKeySizeBits);
        var request = new CertificateRequest(new X500DistinguishedName($"CN={Escape(commonName)}"), rsa,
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
            DateTimeOffset.UtcNow.AddDays(options.ServerValidityDays));
        return Reload(certificate.Export(X509ContentType.Pfx), null);
    }
}
