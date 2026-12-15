using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using RemoteControl.Core.Protocol.V1;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Update;

/// <summary>Файл внутри пакета обновления.</summary>
public sealed class UpdateFileEntry
{
    public string Path { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>Манифест пакета: лежит внутри архива как update.json.</summary>
public sealed class UpdateManifest
{
    public string Product { get; set; } = UpdatePackage.ProductName;
    public string Version { get; set; } = string.Empty;
    public string CreatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
    public List<UpdateFileEntry> Files { get; set; } = [];

    public long TotalSize => Files.Sum(file => file.Size);
}

/// <summary>
/// Пакет автообновления сервера: обычный zip с программой и манифестом update.json
/// (версия + размер и SHA-256 каждого файла). Никаких сторонних библиотек — только
/// System.IO.Compression из состава .NET.
/// </summary>
public static class UpdatePackage
{
    public const string ProductName = "RemoteControl.Server";
    public const string ManifestName = "update.json";

    /// <summary>Предел размера принимаемого пакета.</summary>
    public const int MaxPackageBytes = 32 * 1024 * 1024;

    /// <summary>Что попадает в пакет: сама программа, без данных, журналов и отладки.</summary>
    private static readonly string[] IncludedExtensions =
        [".exe", ".dll", ".json", ".manifest", ".ps1"];

    /// <summary>Файлы данных и настроек, которые в пакет не кладём никогда.</summary>
    private static readonly string[] ExcludedNames =
    [
        "server.json", "auth.json", "sessions.json",
        "ANTIVIRUS-EXCLUSIONS.txt", "update.json",
    ];

    private static readonly string[] ExcludedDirectories = ["logs", "updates", "backup", "certs", "keys"];

    /// <summary>Расширения, которых в пакете быть не должно: отладка и исходники.</summary>
    private static readonly string[] ExcludedExtensions = [".pdb", ".xml", ".cs", ".tmp", ".cache"];

    private static readonly JsonSerializerOptions JsonOptions = new(RcJson.Options)
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Собрать пакет из каталога программы. Возвращает манифест и путь к созданному zip.
    /// </summary>
    public static UpdateManifest Create(string sourceDirectory, string version, string outPath)
    {
        if (!Directory.Exists(sourceDirectory))
        {
            throw new DirectoryNotFoundException($"Каталог программы не найден: {sourceDirectory}");
        }

        var source = Path.GetFullPath(sourceDirectory);
        var manifest = new UpdateManifest
        {
            Version = version,
            CreatedUtc = DateTime.UtcNow.ToString("O"),
        };

        var files = new List<(string FullPath, string Relative)>();
        foreach (var path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, path);
            if (!ShouldInclude(relative))
            {
                continue;
            }

            files.Add((path, relative.Replace('\\', '/')));
        }

        if (files.Count == 0)
        {
            throw new InvalidOperationException($"В каталоге {source} нет файлов программы.");
        }

        files.Sort((left, right) => string.CompareOrdinal(left.Relative, right.Relative));
        foreach (var (fullPath, relative) in files)
        {
            var info = new FileInfo(fullPath);
            manifest.Files.Add(new UpdateFileEntry
            {
                Path = relative,
                Size = info.Length,
                Sha256 = Sha256File(fullPath),
            });
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(outPath))
        {
            File.Delete(outPath);
        }

        using (var archive = ZipFile.Open(outPath, ZipArchiveMode.Create))
        {
            foreach (var (fullPath, relative) in files)
            {
                archive.CreateEntryFromFile(fullPath, relative, CompressionLevel.Optimal);
            }

            var manifestEntry = archive.CreateEntry(ManifestName, CompressionLevel.Optimal);
            using var stream = manifestEntry.Open();
            JsonSerializer.Serialize(stream, manifest, JsonOptions);
        }

        return manifest;
    }

    /// <summary>Прочитать манифест из архива, не распаковывая файлы.</summary>
    public static bool TryReadManifest(byte[] package, out UpdateManifest? manifest, out string error)
    {
        manifest = null;
        error = string.Empty;

        if (package.Length > MaxPackageBytes)
        {
            error = $"Пакет слишком велик: {package.Length} байт (предел {MaxPackageBytes}).";
            return false;
        }

        try
        {
            using var stream = new MemoryStream(package, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            var entry = archive.GetEntry(ManifestName);
            if (entry is null)
            {
                error = $"В архиве нет {ManifestName} — это не пакет обновления.";
                return false;
            }

            using var entryStream = entry.Open();
            manifest = JsonSerializer.Deserialize<UpdateManifest>(entryStream, JsonOptions);
            if (manifest is null)
            {
                error = $"Не удалось разобрать {ManifestName}.";
                return false;
            }

            if (!string.Equals(manifest.Product, ProductName, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Пакет предназначен для «{manifest.Product}», а нужен «{ProductName}».";
                return false;
            }

            if (!Version.TryParse(manifest.Version, out _))
            {
                error = $"Некорректная версия в манифесте: «{manifest.Version}».";
                return false;
            }

            if (manifest.Files.Count == 0)
            {
                error = "В манифесте нет ни одного файла.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "Архив повреждён или это не zip: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Распаковать пакет в каталог и проверить каждый файл по манифесту.
    /// Распаковываются только файлы из манифеста — лишнего в каталог не попадает.
    /// </summary>
    public static bool TryExtract(byte[] package, string targetDirectory, out UpdateManifest? manifest,
        out string error)
    {
        if (!TryReadManifest(package, out manifest, out error))
        {
            return false;
        }

        var target = Path.GetFullPath(targetDirectory);
        try
        {
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            Directory.CreateDirectory(target);

            using var stream = new MemoryStream(package, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

            foreach (var file in manifest!.Files)
            {
                var destination = ResolveInside(target, file.Path);
                if (destination is null)
                {
                    error = $"Недопустимый путь в пакете: «{file.Path}».";
                    return false;
                }

                var entry = archive.GetEntry(file.Path.Replace('\\', '/'));
                if (entry is null)
                {
                    error = $"В архиве нет файла «{file.Path}».";
                    return false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            error = "Не удалось распаковать пакет: " + ex.Message;
            return false;
        }

        return VerifyDirectory(target, manifest, out error);
    }

    /// <summary>Проверить каталог по манифесту: наличие, размер и SHA-256 каждого файла.</summary>
    public static bool VerifyDirectory(string directory, UpdateManifest manifest, out string error)
    {
        error = string.Empty;
        var root = Path.GetFullPath(directory);

        foreach (var file in manifest.Files)
        {
            var path = ResolveInside(root, file.Path);
            if (path is null)
            {
                error = $"Недопустимый путь в манифесте: «{file.Path}».";
                return false;
            }

            if (!File.Exists(path))
            {
                error = $"Файл «{file.Path}» отсутствует.";
                return false;
            }

            var info = new FileInfo(path);
            if (info.Length != file.Size)
            {
                error = $"Размер файла «{file.Path}» не совпадает: {info.Length} вместо {file.Size}.";
                return false;
            }

            var actual = Sha256File(path);
            if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Контрольная сумма файла «{file.Path}» не совпадает.";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Новее ли версия <paramref name="candidate"/>, чем <paramref name="current"/>.
    /// Сравнение идёт по четырём частям: «1.0.0» и «1.0.0.0» — одна и та же версия,
    /// иначе сборка с трёхчастной версией считала бы себя старее самой себя.
    /// </summary>
    public static bool IsNewer(string candidate, string current)
    {
        if (!Version.TryParse(candidate, out var next))
        {
            return false;
        }

        if (!Version.TryParse(current, out var now))
        {
            return true;
        }

        return Normalize(next).CompareTo(Normalize(now)) > 0;
    }

    private static Version Normalize(Version version) => new(
        version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static string Sha256Bytes(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));

    /// <summary>Короткий вид: «1.1.0 (12 файлов, 640 КБ)».</summary>
    public static string Describe(UpdateManifest manifest)
        => $"{manifest.Version} ({manifest.Files.Count} файлов, {manifest.TotalSize / 1024} КБ)";

    private static bool ShouldInclude(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        var segments = normalized.Split('/');
        if (segments.Any(segment => ExcludedDirectories.Contains(segment, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }

        var name = segments[^1];
        if (ExcludedNames.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var extension = Path.GetExtension(name);
        if (ExcludedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IncludedExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Полный путь внутри каталога или null, если манифест пытается выйти наружу.</summary>
    private static string? ResolveInside(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            return null;
        }

        var combined = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return combined.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) ? combined : null;
    }
}
