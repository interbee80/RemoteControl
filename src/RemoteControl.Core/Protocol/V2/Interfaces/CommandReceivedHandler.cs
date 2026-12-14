using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Interfaces;

/// <summary>
/// Обработчик принятой команды: тип и данные как есть, без разбора.
/// </summary>
/// <param name="type">Тип принятой команды.</param>
/// <param name="data">Данные команды. Массив принадлежит вызывающему и больше не используется.</param>
public delegate void CommandReceivedHandler(CommandType type, byte[] data);