using Microsoft.Win32;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Security;

/// <summary>
/// Политика Windows, разрешающая программную отправку Ctrl+Alt+Del (`SendSAS`).
/// </summary>
/// <remarks>
/// `SendSAS` не бросает исключение, когда политика запрещает вызов: он просто ничего не делает, и
/// снаружи это выглядит как «команда отправлена, а экрана безопасности нет». Значение лежит в
/// `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System\SoftwareSASGeneration`:
/// <list type="bullet">
///   <item><c>0</c> или отсутствует — программный SAS запрещён (значение по умолчанию);</item>
///   <item><c>1</c> — разрешено приложениям в интерактивном сеансе;</item>
///   <item><c>2</c> — разрешено службам;</item>
///   <item><c>3</c> — разрешено и приложениям, и службам.</item>
/// </list>
/// Мы ставим <c>3</c>: сервер экрана работает и как служба, и как процесс в сеансе.
/// </remarks>
public static class SasPolicy
{
    /// <summary>Политика разрешает и приложениям, и службам.</summary>
    public const int AllowBoth = 3;

    private const string PolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string PolicyValue = "SoftwareSASGeneration";

    /// <summary>Текущее значение политики; отсутствие значения считается нулём.</summary>
    public static int Read()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(PolicyKey);
            return key?.GetValue(PolicyValue) is int value ? value : 0;
        }
        catch (Exception ex)
        {
            Log.Debug($"Политика SoftwareSASGeneration не прочитана: {ex.Message}", nameof(SasPolicy));
            return 0;
        }
    }

    /// <summary>Разрешён ли программный Ctrl+Alt+Del.</summary>
    public static bool IsAllowed => Read() != 0;

    /// <summary>
    /// Включает программный Ctrl+Alt+Del. Требует прав администратора — вызывается установщиком.
    /// </summary>
    public static bool TryEnable(out string message)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(PolicyKey);
            if (key is null)
            {
                message = $"раздел политики {PolicyKey} недоступен";
                return false;
            }

            var current = key.GetValue(PolicyValue) is int existing ? existing : 0;
            if (current is 1 or 2 or AllowBoth)
            {
                message = $"политика SoftwareSASGeneration уже разрешает Ctrl+Alt+Del (значение {current})";
                return true;
            }

            key.SetValue(PolicyValue, AllowBoth, RegistryValueKind.DWord);
            message = $"политика SoftwareSASGeneration установлена в {AllowBoth}: " +
                      "программный Ctrl+Alt+Del разрешён приложениям и службам";
            Log.Info(message, nameof(SasPolicy));
            return true;
        }
        catch (Exception ex)
        {
            message = $"политику SoftwareSASGeneration изменить не удалось: {ex.Message}. " +
                      "Нужны права администратора; проверьте значение вручную.";
            Log.Warn(message, nameof(SasPolicy));
            return false;
        }
    }

    /// <summary>Понятное объяснение для журнала и строки состояния.</summary>
    public static string Explain(int value) => value switch
    {
        0 => "программный Ctrl+Alt+Del запрещён политикой Windows " +
             "(SoftwareSASGeneration = 0): SendSAS молча ничего не делает. " +
             "Установщик выставляет значение 3",
        1 => "программный Ctrl+Alt+Del разрешён приложениям в интерактивном сеансе",
        2 => "программный Ctrl+Alt+Del разрешён службам",
        _ => "программный Ctrl+Alt+Del разрешён",
    };
}
