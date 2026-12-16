using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Win32;
#pragma warning disable CS0618 // протокол v1 (legacy): записи ввода пока описаны типами v1

namespace RemoteControl.Core.Input;

/// <summary>
/// Состояние управляющих клавиш на удалённой машине по потоку пришедших событий.
/// </summary>
/// <remarks>
/// Нужно для доставки ввода сообщениями окну: сообщения не меняют состояние клавиатуры, поэтому
/// без собственного учёта Shift и Caps Lock окно ввода получает только строчные буквы — на экране
/// входа и в запросе UAC не набрать пароль с заглавными. Символ считается тем же способом, что и в
/// самой Windows: <c>ToUnicodeEx</c> с раскладкой сервера (именно она важна — пароль набирается на
/// удалённой машине, а не на клиентской).
/// </remarks>
public sealed class ModifierState
{
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_CAPITAL = 0x14;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;

    private readonly byte[] _keyboardState = new byte[256];

    /// <summary>Shift нажат (любой из двух).</summary>
    public bool Shift { get; private set; }

    /// <summary>Caps Lock включён.</summary>
    public bool CapsLock { get; private set; }

    /// <summary>Ctrl нажат.</summary>
    public bool Control { get; private set; }

    /// <summary>Alt нажат.</summary>
    public bool Alt { get; private set; }

    /// <summary>Обновляет состояние по пришедшему событию клавиши.</summary>
    public void Observe(InputRecord record)
    {
        var virtualKey = (int)record.Data1;
        if (virtualKey <= 0)
        {
            return;
        }

        var down = record.Kind == InputKind.KeyDown;
        switch (virtualKey)
        {
            case VK_SHIFT or VK_LSHIFT or VK_RSHIFT:
                Shift = down;
                break;
            case VK_CONTROL or VK_LCONTROL or VK_RCONTROL:
                Control = down;
                break;
            case VK_MENU or VK_LMENU or VK_RMENU:
                Alt = down;
                break;
            case VK_CAPITAL when down:
                CapsLock = !CapsLock;
                break;
        }
    }

    /// <summary>
    /// Символ, который даст эта клавиша при текущем состоянии Shift/Caps в раскладке сервера.
    /// Возвращает 0, если клавиша символа не даёт (стрелки, F-клавиши, управляющие).
    /// </summary>
    public ushort ToChar(ushort virtualKey, ushort scanCode) => ToChar(virtualKey, scanCode, IntPtr.Zero);

    /// <summary>
    /// Символ для клавиши в раскладке <paramref name="layout"/>; ноль — раскладка потока.
    /// Раскладку нужно брать у **окна-получателя**: у экрана входа и запроса UAC она своя, и
    /// символ должен совпасть именно с ней, иначе вместо «a» уедет «ф».
    /// </summary>
    public ushort ToChar(ushort virtualKey, ushort scanCode, IntPtr layout)
    {
        if (virtualKey == 0)
        {
            return 0;
        }

        Array.Clear(_keyboardState);
        if (Shift)
        {
            _keyboardState[VK_SHIFT] = 0x80;
        }

        if (Control)
        {
            _keyboardState[VK_CONTROL] = 0x80;
        }

        if (Alt)
        {
            _keyboardState[VK_MENU] = 0x80;
        }

        if (CapsLock)
        {
            // Младший бит — включён, старший — нажат; для перевода достаточно младшего.
            _keyboardState[VK_CAPITAL] = 0x01;
        }

        var targetLayout = layout != IntPtr.Zero ? layout : User32.GetKeyboardLayout(0);
        var buffer = new char[4];
        var count = User32.ToUnicodeEx(virtualKey, scanCode, _keyboardState, buffer, buffer.Length, 0, targetLayout);
        return count == 1 && buffer[0] >= ' ' ? buffer[0] : (ushort)0;
    }

    /// <summary>Сбрасывает состояние — например, при отключении клиента.</summary>
    public void Reset()
    {
        Shift = false;
        Control = false;
        Alt = false;
        CapsLock = false;
    }
}
