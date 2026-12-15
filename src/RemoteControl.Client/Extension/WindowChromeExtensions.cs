using System.Windows;

namespace RemoteControl.Client.Extension;

/// <summary>Расширения окна: тёмный заголовок одним вызовом.</summary>
/// <remarks>
/// Палитра приложения тёмная, а системный заголовок Windows по умолчанию светлый — окно
/// выглядит «отрезанным» от содержимого. Вызов: <c>this.Ext()</c> в конструкторе окна.
/// </remarks>
public static class WindowChromeExtensions
{
    /// <summary>Включает тёмный заголовок окна и возвращает это же окно.</summary>
    public static T Ext<T>(this T window) where T : Window
    {
        WindowChrome.UseDarkTitleBar(window);
        return window;
    }
}
