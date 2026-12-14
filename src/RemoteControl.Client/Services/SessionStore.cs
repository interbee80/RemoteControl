using System.IO;
using System.Text;
using System.Text.Json;
using RemoteControl.Client.Models;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Security;
using RemoteControl.Core.Util;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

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
