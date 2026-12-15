using RemoteControl.Client.Models;
using System.IO;
using System.Text;
using System.Text.Json;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Util;

namespace RemoteControl.Client.Services;

/// <summary>Список сохранённых подключений: чтение и запись рядом с данными клиента.</summary>
/// <remarks>
/// Формат — обычный JSON, файл лежит в каталоге данных клиента (рядом с прежними профилями).
/// Если файла нет или он испорчен, список начинается с одного подключения на этот компьютер:
/// так пустое окно не выглядит поломкой.
/// </remarks>
public sealed class ConnectionBook
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,

        // В файл попадают только данные подключения: вычисляемые подписи плитки (Caption,
        // Address, HasPassword) сериализовать незачем.
        IgnoreReadOnlyProperties = true,
    };

    private readonly string _path;

    public ConnectionBook(string? path = null)
        => _path = path ?? Path.Combine(RcPaths.ClientRoot, "connections-v2.json");

    /// <summary>Файл списка подключений.</summary>
    public string FilePath => _path;

    /// <summary>Читает список подключений.</summary>
    public List<SavedConnection> Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return CreateDefault();
            }

            var json = File.ReadAllText(_path, Encoding.UTF8);
            var connections = JsonSerializer.Deserialize<List<SavedConnection>>(json, JsonOptions);
            if (connections is null || connections.Count == 0)
            {
                return CreateDefault();
            }

            return connections;
        }
        catch (Exception ex)
        {
            Log.Warn($"Список подключений не прочитан ({ex.Message}), начинаю с пустого.", nameof(ConnectionBook));
            return CreateDefault();
        }
    }

    /// <summary>Записывает список подключений.</summary>
    public void Save(IEnumerable<SavedConnection> connections)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(connections.ToList(), JsonOptions);
            File.WriteAllText(_path, json, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Warn($"Список подключений не сохранён: {ex.Message}", nameof(ConnectionBook));
        }
    }

    private List<SavedConnection> CreateDefault() =>
    [
        new SavedConnection { Name = "Этот компьютер", Host = "127.0.0.1", Port = 7451 },
    ];
}
