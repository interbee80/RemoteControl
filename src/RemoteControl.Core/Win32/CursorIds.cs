namespace RemoteControl.Core.Win32;

/// <summary>
/// Идентификаторы стандартных курсоров Windows для <c>LoadCursor(IntPtr.Zero, id)</c>.
/// </summary>
/// <remarks>
/// Нужны, чтобы узнать, какой курсор сейчас у рабочего стола: система отдаёт дескриптор, и
/// сравнить его можно только с дескриптором того же стандартного курсора. Числа — из `winuser.h`,
/// менять их нельзя.
/// </remarks>
public static class CursorIds
{
    public const int Arrow = 32512;
    public const int IBeam = 32513;
    public const int Wait = 32514;
    public const int Cross = 32515;
    public const int UpArrow = 32516;
    public const int SizeNWSE = 32642;
    public const int SizeNESW = 32643;
    public const int SizeWE = 32644;
    public const int SizeNS = 32645;
    public const int SizeAll = 32646;
    public const int No = 32648;
    public const int Hand = 32649;
    public const int AppStarting = 32650;
    public const int Help = 32651;
}
