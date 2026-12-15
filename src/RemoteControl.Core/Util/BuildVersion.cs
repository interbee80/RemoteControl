using System.Reflection;

namespace RemoteControl.Core.Util;

/// <summary>Версия текущей сборки: то, что показывает автообновление и сравнивает сервер.</summary>
public static class BuildVersion
{
    /// <summary>Версия исполняемой сборки, например «1.0.2».</summary>
    public static string Current { get; } = ReadCurrent();

    private static string ReadCurrent()
    {
        var assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var version = assembly.GetName().Version;
        return version is null ? "0.0.0" : version.ToString(3);
    }
}
