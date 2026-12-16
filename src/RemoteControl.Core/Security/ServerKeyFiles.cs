using System.Security.Cryptography;

namespace RemoteControl.Core.Security;

/// <summary>
/// Файлы-ключи сервера. Ключ — это просто набор байт: любой файл в каталоге keys
/// размером 32…256 байт считается действительным. Сервер хранит только SHA-256
/// содержимого и никогда не сравнивает байты напрямую, поэтому ключ нельзя
/// «подобрать по префиксу», а список файлов можно менять на ходу: положили файл —
/// он сразу работает, удалили — перестал.
/// </summary>
public sealed class KeyFileStore
{
    /// <summary>Минимальный размер файла-ключа.</summary>
    public const int MinBytes = 32;

    /// <summary>Максимальный размер файла-ключа.</summary>
    public const int MaxBytes = 256;

    /// <summary>Размер генерируемого ключа: от 64 до 128 байт.</summary>
    public const int DefaultMinBytes = 64;

    public const int DefaultMaxBytes = 128;

    private readonly string _directory;
    private readonly object _gate = new();
    private List<Entry> _entries = [];
    private string? _signature;
    private string _error = string.Empty;

    public KeyFileStore(string directory) => _directory = directory;

    public string Directory => _directory;

    /// <summary>Ошибка чтения каталога (если была) — показывается в журнале и статусе.</summary>
    public string LastError
    {
        get
        {
            lock (_gate)
            {
                return _error;
            }
        }
    }

    public sealed record Entry(string FileName, string Path, byte[] Sha256, int Length);

    public static bool IsAcceptableSize(long length) => length is >= MinBytes and <= MaxBytes;

    /// <summary>Действительные ключи: файлы подходящего размера из каталога keys.</summary>
    public IReadOnlyList<Entry> List()
    {
        Refresh();
        lock (_gate)
        {
            return _entries;
        }
    }

    /// <summary>Проверка предъявленного клиентом набора байт.</summary>
    public bool TryMatch(byte[] bytes, out string fileName)
    {
        fileName = string.Empty;
        if (bytes.Length is < MinBytes or > MaxBytes)
        {
            return false;
        }

        var hash = SHA256.HashData(bytes);
        Refresh();
        List<Entry> entries;
        lock (_gate)
        {
            entries = _entries;
        }

        foreach (var entry in entries)
        {
            if (CryptographicOperations.FixedTimeEquals(hash, entry.Sha256))
            {
                fileName = entry.FileName;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Создать новый файл-ключ в каталоге keys. Размер по умолчанию — случайный
    /// в диапазоне 64…128 байт. Возвращает полный путь созданного файла.
    /// </summary>
    public string Generate(string? fileName = null, int? bytes = null)
    {
        var length = bytes ?? RandomNumberGenerator.GetInt32(DefaultMinBytes, DefaultMaxBytes + 1);
        if (length is < MinBytes or > MaxBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes),
                $"Размер файла-ключа должен быть от {MinBytes} до {MaxBytes} байт.");
        }

        System.IO.Directory.CreateDirectory(_directory);
        var name = string.IsNullOrWhiteSpace(fileName)
            ? $"key-{DateTime.Now:yyyyMMdd-HHmmss}-{RandomNumberGenerator.GetInt32(0x1000, 0xFFFF):x4}.bin"
            : fileName!;

        var path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(length));
        Refresh();
        return path;
    }

    private void Refresh()
    {
        string signature;
        var paths = new List<string>();
        try
        {
            if (System.IO.Directory.Exists(_directory))
            {
                foreach (var path in System.IO.Directory.EnumerateFiles(_directory))
                {
                    paths.Add(path);
                }
            }
        }
        catch
        {
            return;
        }

        // Подпись каталога: имена, размеры и время изменения файлов. Так замечаются
        // и новые ключи, и правка содержимого существующего файла.
        paths.Sort(StringComparer.OrdinalIgnoreCase);
        var builder = new System.Text.StringBuilder();
        foreach (var path in paths)
        {
            try
            {
                var info = new FileInfo(path);
                builder.Append(info.Name).Append('|').Append(info.Length).Append('|')
                    .Append(info.LastWriteTimeUtc.Ticks).Append(';');
            }
            catch
            {
                // файл исчез между перечислением и чтением — просто не учитываем
            }
        }

        signature = builder.ToString();
        lock (_gate)
        {
            if (_signature == signature)
            {
                return;
            }
        }

        var found = new List<Entry>();
        var error = string.Empty;
        foreach (var path in paths)
        {
            try
            {
                var data = File.ReadAllBytes(path);
                if (!IsAcceptableSize(data.Length))
                {
                    continue;
                }

                found.Add(new Entry(Path.GetFileName(path), path, SHA256.HashData(data), data.Length));
            }
            catch (Exception ex)
            {
                error = $"файл {Path.GetFileName(path)}: {ex.Message}";
            }
        }

        lock (_gate)
        {
            _entries = found;
            _signature = signature;
            _error = error;
        }
    }
}
