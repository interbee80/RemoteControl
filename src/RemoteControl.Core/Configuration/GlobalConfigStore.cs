using System.Text.Json;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Configuration;

/// <summary>
/// Хранение общих настроек в файле: чтение с приведением к допустимым пределам и запись.
/// </summary>
/// <remarks>
/// Отсутствующий или испорченный файл не мешает работе: берутся умолчания, а причина уходит в журнал.
/// Настройки — это удобство, а не условие запуска.
/// </remarks>
public static class GlobalConfigStore
{
    /// <summary>Имя файла в каталоге данных приложения.</summary>
    public const string FileName = "config.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Читает настройки; если файла нет или он испорчен — возвращает умолчания.</summary>
    public static GlobalConfig Load(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var path = Path.Combine(dataDirectory, FileName);

        GlobalConfig config;
        try
        {
            if (!File.Exists(path))
            {
                config = new GlobalConfig();
            }
            else
            {
                config = JsonSerializer.Deserialize<GlobalConfig>(File.ReadAllText(path), Options)
                    ?? new GlobalConfig();
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Общие настройки не прочитаны ({ex.Message}), работаю на умолчаниях.",
                nameof(GlobalConfigStore));
            config = new GlobalConfig();
        }

        foreach (var change in config.Normalize())
        {
            Log.Warn($"Общие настройки: {change}", nameof(GlobalConfigStore));
        }

        return config;
    }

    /// <summary>Записывает настройки в файл каталога данных.</summary>
    public static void Save(string dataDirectory, GlobalConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(config);

        var path = Path.Combine(dataDirectory, FileName);
        Directory.CreateDirectory(dataDirectory);
        File.WriteAllText(path, JsonSerializer.Serialize(config, Options));
    }
}