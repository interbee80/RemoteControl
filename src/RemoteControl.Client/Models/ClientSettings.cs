using System.IO;
using System.Text.Json;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Discovery.V2;
using RemoteControl.Core.Util;

namespace RemoteControl.Client.Models;

/// <summary>
/// Глобальные настройки клиента — то, что относится не к одному подключению, а ко всему клиенту.
/// </summary>
/// <remarks>
/// Пока здесь только проверка «ПК в сети»: включена ли она и как часто повторяется. Файл лежит
/// отдельно от списка подключений (<c>settings.json</c> рядом с <c>connections-v2.json</c>),
/// потому что это настройка поведения, а не данные подключения к конкретному серверу.
/// </remarks>
public sealed class ClientSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Проверять ли, отвечают ли ПК из списка подключений.</summary>
    public bool PresenceProbeEnabled { get; set; } = true;

    /// <summary>Как часто проверять, секунд. Ноль или меньше — только при запуске.</summary>
    public int PresenceProbeSeconds { get; set; } = 30;

    /// <summary>UDP-порт обнаружения — тот же, что у сервера.</summary>
    public int DiscoveryPort { get; set; } = DiscoveryWire.DefaultPort;

    /// <summary>Файл настроек клиента.</summary>
    public static string FilePath => RcPaths.ClientSettingsFile;

    /// <summary>Читает настройки; если файла нет — создаёт с умолчаниями.</summary>
    public static ClientSettings LoadOrCreate()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var settings = JsonSerializer.Deserialize<ClientSettings>(json, JsonOptions);
                if (settings is not null)
                {
                    return settings.Sanitized();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Настройки клиента не прочитаны ({ex.Message}), взяты умолчания.", nameof(ClientSettings));
        }

        var created = new ClientSettings();
        created.Save();
        return created;
    }

    /// <summary>Сохраняет настройки; ошибка не должна ломать работу клиента.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath) ?? RcPaths.ClientRoot);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Sanitized(), JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Warn($"Настройки клиента не сохранены: {ex.Message}", nameof(ClientSettings));
        }
    }

    /// <summary>Приводит значения к разумным пределам: файл правят и руками.</summary>
    public ClientSettings Sanitized()
    {
        if (PresenceProbeSeconds is < 0 or > 3600)
        {
            PresenceProbeSeconds = 30;
        }

        if (DiscoveryPort is <= 0 or > 65535)
        {
            DiscoveryPort = DiscoveryWire.DefaultPort;
        }

        return this;
    }
}
