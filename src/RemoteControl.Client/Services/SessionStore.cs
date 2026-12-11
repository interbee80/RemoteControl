using System.IO;
using System.Text;
using System.Text.Json;
using RemoteControl.Client.Models;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol;
using RemoteControl.Core.Security;
using RemoteControl.Core.Util;

namespace RemoteControl.Client.Services;

/// <summary>Хранилище профилей сеансов и настроек клиента (sessions.json).</summary>
public sealed class SessionStore
{
    private static readonly JsonSerializerOptions Options = new(RcJson.Options)
    {
        WriteIndented = true,
    };

    public ClientSettings Settings { get; private set; } = new();

    public IReadOnlyList<SessionProfile> Profiles => Settings.Profiles;

    public void Load()
    {
        RcPaths.EnsureClientLayout();
        try
        {
            if (!File.Exists(RcPaths.ClientSessionsFile))
            {
                Settings = new ClientSettings();
                return;
            }

            var json = File.ReadAllText(RcPaths.ClientSessionsFile, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<ClientSettings>(json, Options);
            Settings = loaded ?? new ClientSettings();
            Log.Info($"Загружено профилей сеансов: {Settings.Profiles.Count}", nameof(SessionStore));
        }
        catch (Exception ex)
        {
            Log.Error($"Не удалось прочитать профили сеансов: {ex.Message}", nameof(SessionStore));
            Settings = new ClientSettings();
        }
    }

    public void Save()
    {
        try
        {
            RcPaths.EnsureClientLayout();
            var json = JsonSerializer.Serialize(Settings, Options);
            File.WriteAllText(RcPaths.ClientSessionsFile, json, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Error($"Не удалось сохранить профили сеансов: {ex.Message}", nameof(SessionStore));
        }
    }

    public void AddOrUpdate(SessionProfile profile)
    {
        var index = Settings.Profiles.FindIndex(p => p.Id == profile.Id);
        if (index >= 0)
        {
            Settings.Profiles[index] = profile;
        }
        else
        {
            Settings.Profiles.Add(profile);
        }

        Save();
    }

    public void Remove(SessionProfile profile)
    {
        Settings.Profiles.RemoveAll(p => p.Id == profile.Id);
        if (Settings.LastProfileId == profile.Id)
        {
            Settings.LastProfileId = null;
        }

        Save();
    }

    // ---------------------------------------------------------------- секреты

    /// <summary>Шифрование пароля через DPAPI (привязка к текущему пользователю).</summary>
    public static string? Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain))
        {
            return null;
        }

        try
        {
            var cipher = Dpapi.Protect(Encoding.UTF8.GetBytes(plain));
            return Convert.ToBase64String(cipher);
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось зашифровать пароль: {ex.Message}", nameof(SessionStore));
            return null;
        }
    }

    public static string? Unprotect(string? cipherBase64)
    {
        if (string.IsNullOrEmpty(cipherBase64))
        {
            return null;
        }

        try
        {
            var cipher = Convert.FromBase64String(cipherBase64);
            return Dpapi.TryUnprotect(cipher, out var plain) ? Encoding.UTF8.GetString(plain) : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>Импортированный файл-ключ .rckey.</summary>
public sealed class KeyEntry
{
    public required string KeyId { get; init; }
    public required string DisplayName { get; init; }
    public required string FilePath { get; init; }
    public Permissions Permissions { get; init; }
    public string? ExpiresUtc { get; init; }
    public string ServerHost { get; init; } = string.Empty;
    public int ServerPort { get; init; }
    public string? Comment { get; init; }

    public bool IsExpired => DateTime.TryParse(ExpiresUtc, null,
        System.Globalization.DateTimeStyles.RoundtripKind, out var when) && when.ToUniversalTime() < DateTime.UtcNow;

    public override string ToString() => $"{DisplayName} ({Permissions})";
}

/// <summary>Каталог файлов-ключей клиента: импорт, хранение пароля, открытие сертификата.</summary>
public sealed class ClientKeyStore
{
    public IReadOnlyList<KeyEntry> List()
    {
        var result = new List<KeyEntry>();
        try
        {
            RcPaths.EnsureClientLayout();
            foreach (var file in Directory.GetFiles(RcPaths.ClientKeysDirectory, "*.rckey"))
            {
                try
                {
                    var envelope = KeyFile.Load(file);
                    result.Add(new KeyEntry
                    {
                        KeyId = envelope.KeyId,
                        DisplayName = envelope.DisplayName,
                        FilePath = file,
                        Permissions = envelope.Permissions,
                        ExpiresUtc = envelope.ExpiresUtc,
                        ServerHost = envelope.ServerHost,
                        ServerPort = envelope.ServerPort,
                        Comment = envelope.Comment,
                    });
                }
                catch (Exception ex)
                {
                    Log.Warn($"Файл-ключ {Path.GetFileName(file)} пропущен: {ex.Message}", nameof(ClientKeyStore));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Чтение каталога ключей: {ex.Message}", nameof(ClientKeyStore));
        }

        return result.OrderBy(k => k.DisplayName).ToList();
    }

    /// <summary>Импорт файла-ключа: копирование в каталог клиента и проверка пароля.</summary>
    public KeyEntry Import(string sourcePath, string? password, bool rememberPassword, out string error)
    {
        error = string.Empty;
        RcPaths.EnsureClientLayout();

        KeyFileEnvelope envelope;
        try
        {
            envelope = KeyFile.Load(sourcePath);
        }
        catch (Exception ex)
        {
            error = "Не удалось прочитать файл-ключ: " + ex.Message;
            return null!;
        }

        if (!KeyFile.TryOpen(envelope, password, out var key, out var openError) || key is null)
        {
            error = openError;
            return null!;
        }

        using (key)
        {
            if (!key.SignatureValid)
            {
                error = "Подпись файла-ключа недействительна: файл повреждён или подделан.";
                return null!;
            }
        }

        var targetPath = RcPaths.ClientKeyFile(envelope.KeyId);
        try
        {
            File.Copy(sourcePath, targetPath, overwrite: true);
        }
        catch (Exception ex)
        {
            error = "Не удалось скопировать файл-ключ: " + ex.Message;
            return null!;
        }

        SetRememberedPassword(envelope.KeyId, rememberPassword ? password : null);

        Log.Info($"Импортирован файл-ключ «{envelope.DisplayName}» ({envelope.Permissions})", nameof(ClientKeyStore));

        return new KeyEntry
        {
            KeyId = envelope.KeyId,
            DisplayName = envelope.DisplayName,
            FilePath = targetPath,
            Permissions = envelope.Permissions,
            ExpiresUtc = envelope.ExpiresUtc,
            ServerHost = envelope.ServerHost,
            ServerPort = envelope.ServerPort,
            Comment = envelope.Comment,
        };
    }

    public void Delete(string keyId)
    {
        try
        {
            if (File.Exists(RcPaths.ClientKeyFile(keyId)))
            {
                File.Delete(RcPaths.ClientKeyFile(keyId));
            }

            if (File.Exists(RcPaths.ClientSecretFile(keyId)))
            {
                File.Delete(RcPaths.ClientSecretFile(keyId));
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Удаление ключа {keyId}: {ex.Message}", nameof(ClientKeyStore));
        }
    }

    public string? GetRememberedPassword(string keyId)
    {
        try
        {
            var path = RcPaths.ClientSecretFile(keyId);
            if (!File.Exists(path))
            {
                return null;
            }

            var raw = File.ReadAllBytes(path);
            return Dpapi.TryUnprotect(raw, out var plain) ? Encoding.UTF8.GetString(plain) : null;
        }
        catch
        {
            return null;
        }
    }

    public void SetRememberedPassword(string keyId, string? password)
    {
        try
        {
            var path = RcPaths.ClientSecretFile(keyId);
            if (string.IsNullOrEmpty(password))
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return;
            }

            RcPaths.EnsureClientLayout();
            File.WriteAllBytes(path, Dpapi.Protect(Encoding.UTF8.GetBytes(password)));
        }
        catch (Exception ex)
        {
            Log.Warn($"Сохранение пароля ключа: {ex.Message}", nameof(ClientKeyStore));
        }
    }

    /// <summary>Открыть сертификат из импортированного ключа.</summary>
    public ImportedKey? Open(string keyId, string? password, out string error)
    {
        error = string.Empty;
        var path = RcPaths.ClientKeyFile(keyId);
        if (!File.Exists(path))
        {
            error = "Файл-ключ не найден в каталоге клиента.";
            return null;
        }

        try
        {
            var envelope = KeyFile.Load(path);
            return KeyFile.Open(envelope, password);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public KeyFileEnvelope? ReadEnvelope(string keyId)
    {
        var path = RcPaths.ClientKeyFile(keyId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return KeyFile.Load(path);
        }
        catch
        {
            return null;
        }
    }
}
