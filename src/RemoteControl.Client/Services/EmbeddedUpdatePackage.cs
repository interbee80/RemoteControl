using System.IO;
using System.Reflection;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Update;

namespace RemoteControl.Client.Services;

/// <summary>
/// Пакет обновления сервера, встроенный в клиент при сборке.
/// </summary>
/// <remarks>
/// Пакет собирается таргетом <c>BuildServerUpdatePackage</c> из Release-публикации сервера и
/// кладётся в ресурсы клиента под именем <see cref="ResourceName"/>. Если пакета нет (клиент
/// собран без пайпа или упаковка не удалась), клиент молчит, а не падает: обновление сервера —
/// дополнительная возможность, а не условие подключения.
/// </remarks>
public sealed class EmbeddedUpdatePackage : IEmbeddedUpdatePackage
{
    /// <summary>Имя встроенного ресурса.</summary>
    public const string ResourceName = "RemoteControl.Server.Update.zip";

    /// <summary>
    /// Достаёт пакет и читает его манифест. Возвращает <c>false</c>, если пакета нет или он
    /// испорчен.
    /// </summary>
    public bool TryGet(out byte[] package, out UpdateManifest? manifest)
    {
        package = [];
        manifest = null;

        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                return false;
            }

            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();

            if (!UpdatePackage.TryReadManifest(bytes, out manifest, out var error))
            {
                Log.Warn($"Пакет обновления в клиенте испорчен: {error}", nameof(EmbeddedUpdatePackage));
                return false;
            }

            package = bytes;
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Пакет обновления не прочитан: {ex.Message}", nameof(EmbeddedUpdatePackage));
            return false;
        }
    }

    /// <inheritdoc />
    public string? Version => TryGet(out _, out var manifest) ? manifest?.Version : null;
}
