namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>
/// Вид курсора. Значения повторяют смысл стандартных курсоров Windows (<c>IDC_*</c>),
/// поэтому клиент рисует такой курсор своим системным, не дожидаясь картинки с сервера.
/// </summary>
/// <remarks>
/// <see cref="None"/> означает «вид не опознан»: рисовать нужно по изображению, которое
/// приходит вместе с видом. Любое неизвестное значение этого перечисления клиент трактует
/// так же — как <see cref="None"/>, а не как ошибку: набор видов может расшириться.
/// </remarks>
public enum CursorType : ushort
{
    /// <summary>Вид не опознан — рисуем по присланному изображению.</summary>
    None = 0,

    /// <summary>Обычная стрелка (<c>IDC_ARROW</c>).</summary>
    Arrow = 1,

    /// <summary>Текстовый курсор (<c>IDC_IBEAM</c>).</summary>
    IBeam = 2,

    /// <summary>Занят: песочные часы или круг (<c>IDC_WAIT</c>).</summary>
    Wait = 3,

    /// <summary>Прицел (<c>IDC_CROSS</c>).</summary>
    Cross = 4,

    /// <summary>Стрелка вверх (<c>IDC_UPARROW</c>).</summary>
    UpArrow = 5,

    /// <summary>Изменение размера по диагонали ↖↘ (<c>IDC_SIZENWSE</c>).</summary>
    SizeNWSE = 6,

    /// <summary>Изменение размера по диагонали ↗↙ (<c>IDC_SIZENESW</c>).</summary>
    SizeNESW = 7,

    /// <summary>Изменение размера по горизонтали ↔ (<c>IDC_SIZEWE</c>).</summary>
    SizeWE = 8,

    /// <summary>Изменение размера по вертикали ↕ (<c>IDC_SIZENS</c>).</summary>
    SizeNS = 9,

    /// <summary>Перемещение во все стороны (<c>IDC_SIZEALL</c>).</summary>
    SizeAll = 10,

    /// <summary>Запрещено (<c>IDC_NO</c>).</summary>
    No = 11,

    /// <summary>Указатель на ссылку — рука (<c>IDC_HAND</c>).</summary>
    Hand = 12,

    /// <summary>Запуск приложения в фоне: стрелка с песочными часами (<c>IDC_APPSTARTING</c>).</summary>
    AppStarting = 13,

    /// <summary>Справка: стрелка со знаком вопроса (<c>IDC_HELP</c>).</summary>
    Help = 14,
}
