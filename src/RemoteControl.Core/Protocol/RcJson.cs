using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteControl.Core.Protocol;

/// <summary>Единые настройки JSON для всего протокола.</summary>
public static class RcJson
{
    /// <summary>Версия протокола, поддерживаемая этой сборкой.</summary>
    public const int ProtocolVersion = 1;

    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 32,
            WriteIndented = false,
        };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8)
        => utf8.Length == 0 ? default : JsonSerializer.Deserialize<T>(utf8, Options);

    public static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";
}

/// <summary>Ошибка протокола/транспорта.</summary>
public sealed class RcProtocolException : Exception
{
    public RcProtocolException(string message) : base(message)
    {
    }

    public RcProtocolException(string message, Exception inner) : base(message, inner)
    {
    }
}
