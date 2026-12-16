using System.Runtime.InteropServices;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Win32;

namespace RemoteControl.Server.V2;

/// <summary>
/// Читает курсор рабочего стола сервера: где он, виден ли и какой у него вид.
/// </summary>
/// <remarks>
/// Вид передаётся протокольным перечислением <see cref="CursorType"/>: клиент по нему ставит
/// своему указателю тот же вид, что у сервера (стрелка, текстовый, рука, изменение размера).
/// Сравнение идёт по дескрипторам стандартных курсоров системы — они одни на процесс и не Меняются,
/// пока приложение не подменило курсор своим. Свой курсор приложения не распознаётся и уходит
/// как стрелка: передавать картинку произвольного курсора мы пока не стали (см. `TODO.md`).
/// </remarks>
public sealed class CursorReporter
{
    /// <summary>Стандартные курсоры системы: дескриптор и то, чем он является на проводе.</summary>
    private static readonly (int Id, CursorType Type)[] StandardCursors =
    [
        (CursorIds.Arrow, CursorType.Arrow),
        (CursorIds.IBeam, CursorType.IBeam),
        (CursorIds.Wait, CursorType.Wait),
        (CursorIds.Cross, CursorType.Cross),
        (CursorIds.UpArrow, CursorType.UpArrow),
        (CursorIds.SizeNWSE, CursorType.SizeNWSE),
        (CursorIds.SizeNESW, CursorType.SizeNESW),
        (CursorIds.SizeWE, CursorType.SizeWE),
        (CursorIds.SizeNS, CursorType.SizeNS),
        (CursorIds.SizeAll, CursorType.SizeAll),
        (CursorIds.No, CursorType.No),
        (CursorIds.Hand, CursorType.Hand),
        (CursorIds.AppStarting, CursorType.AppStarting),
        (CursorIds.Help, CursorType.Help),
    ];

    private readonly Dictionary<IntPtr, CursorType> _byHandle = [];
    private bool _warnedAboutUnknown;

    public CursorReporter()
    {
        foreach (var (id, type) in StandardCursors)
        {
            var handle = User32.LoadCursor(IntPtr.Zero, new IntPtr(id));
            if (handle != IntPtr.Zero)
            {
                _byHandle[handle] = type;
            }
        }
    }

    /// <summary>Сколько видов курсора удалось опознать (для журнала и самотеста).</summary>
    public int KnownShapes => _byHandle.Count;

    /// <summary>
    /// Текущее состояние курсора. Возвращает <c>false</c>, если курсор прочитать не удалось
    /// (например, рабочий стол недоступен) — тогда отправлять нечего.
    /// </summary>
    public bool TryRead(out CursorType shape, out bool visible, out int screenX, out int screenY)
    {
        shape = CursorType.Arrow;
        visible = false;
        screenX = 0;
        screenY = 0;

        var info = new Win32Types.CURSORINFO { cbSize = Marshal.SizeOf<Win32Types.CURSORINFO>() };
        if (!User32.GetCursorInfo(ref info))
        {
            return false;
        }

        visible = info.flags == Win32Types.CURSOR_SHOWING;
        screenX = info.ptScreenPos.X;
        screenY = info.ptScreenPos.Y;

        if (info.hCursor != IntPtr.Zero && _byHandle.TryGetValue(info.hCursor, out var known))
        {
            shape = known;
            return true;
        }

        // Курсор приложения (своя картинка) не опознан: показываем стрелку и говорим об этом один раз.
        if (visible && !_warnedAboutUnknown)
        {
            _warnedAboutUnknown = true;
            Core.Diagnostics.Log.Debug("Курсор приложения не распознан — передаётся как стрелка",
                nameof(CursorReporter));
        }

        return true;
    }
}
