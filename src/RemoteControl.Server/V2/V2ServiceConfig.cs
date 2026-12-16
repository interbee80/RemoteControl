using System.Text.Json;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Util;

namespace RemoteControl.Server.V2;

/// <summary>
/// Настройки сервера нового протокола: порт, пароль и параметры передачи.
/// </summary>
/// <remarks>
/// Отдельный файл от <c>server.json</c> старого протокола: у служб разные имена и разные
/// настройки, и общий файл означал бы, что правка одной ветки ломает другую. Пароль хранится
/// только хешем — сам пароль показывается один раз при установке.
/// </remarks>
public sealed class V2ServiceConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Порт, на котором слушает сервер.</summary>
    public int Port { get; set; } = 7451;

    /// <summary>Хеш пароля сервера (PBKDF2), сам пароль не хранится.</summary>
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>Частота кадров по умолчанию.</summary>
    public int FrameRate { get; set; } = 15;

    /// <summary>Качество JPEG по умолчанию.</summary>
    public int Quality { get; set; } = 70;

    /// <summary>
    /// Показывать клиенту защищённый рабочий стол: UAC и экран входа в систему. Включено по
    /// умолчанию — без этого окна UAC и экран Ctrl+Alt+Del выглядели бы застывшей картинкой.
    /// Выключают там, где администратор не должен видеть экран входа удалённой машины.
    /// </summary>
    public bool SecureDesktop { get; set; } = true;

    /// <summary>
    /// UDP-порт обнаружения: на него клиент шлёт «кто здесь сервер» — широковещательно или
    /// конкретному адресу, чтобы показать в списке подключений, жив ли ПК, и его версию.
    /// </summary>
    public int DiscoveryPort { get; set; } = Core.Discovery.V2.DiscoveryWire.DefaultPort;

    /// <summary>Файл настроек нового сервера.</summary>
    public static string FilePath => Path.Combine(RcPaths.ServerRoot, "v2.json");

    /// <summary>Читает настройки; если файла нет — создаёт с новым паролем.</summary>
    public static (V2ServiceConfig Config, string? NewPassword) LoadOrCreate()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<V2ServiceConfig>(json, JsonOptions);
                if (loaded is not null && loaded.PasswordHash.Length > 0)
                {
                    return (loaded, null);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Настройки нового сервера не прочитаны ({ex.Message}), создаю заново.",
                nameof(V2ServiceConfig));
        }

        // Пароль генерируем один раз и показываем: иначе поставить службу и не узнать пароль.
        var password = Core.Security.PasswordHasher.Generate(20);
        var config = new V2ServiceConfig
        {
            PasswordHash = Core.Security.PasswordHasher.Hash(password),
        };

        Save(config);
        return (config, password);
    }

    /// <summary>Записывает настройки. Возвращает причину отказа вместо исключения.</summary>
    public static bool TrySave(V2ServiceConfig config, out string error)
    {
        try
        {
            Directory.CreateDirectory(RcPaths.ServerRoot);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(config, JsonOptions));
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            // Каталог данных сервера доступен только администраторам: установку надо запускать
            // с правами, и об этом нужно сказать словами, а не трассировкой.
            error = $"настройки не записаны в {FilePath}: {ex.Message} (нужны права администратора)";
            return false;
        }
    }

    /// <summary>Записывает настройки, бросая исключение при отказе.</summary>
    private static void Save(V2ServiceConfig config)
    {
        if (!TrySave(config, out var error))
        {
            throw new InvalidOperationException(error);
        }
    }
}
