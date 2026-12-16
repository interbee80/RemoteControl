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
/// Политику мы **не меняем**: она ослабляет защиту машины, и решать это администратору. Сервер
/// только читает значение и честно сообщает, что Ctrl+Alt+Del запрещён, — иначе кнопка выглядит
/// «отправленной», а экрана безопасности нет.
/// </remarks>
public static class SasPolicy
{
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
