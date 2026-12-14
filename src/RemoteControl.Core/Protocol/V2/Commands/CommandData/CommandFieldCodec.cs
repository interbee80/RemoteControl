using System.Reflection;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Запись и чтение одного поля команды по типу его свойства. Ширина значения на проводе
/// задаётся самим типом — так описание полей остаётся простым списком свойств, а не
/// отдельной таблицей смещений.
/// </summary>
internal static class CommandFieldCodec
{
    public static void Write(CommandWriter writer, PropertyInfo property, BaseCommandData command)
    {
        var value = property.GetValue(command);

        switch (value)
        {
            case byte asByte:
                writer.WriteByte(asByte);
                return;

            case bool asBool:
                writer.WriteByte((byte)(asBool ? 1 : 0));
                return;

            case ushort asUInt16:
                writer.WriteUInt16(asUInt16);
                return;

            case uint asUInt32:
                writer.WriteUInt32(asUInt32);
                return;

            case int asInt when asInt >= 0:
                writer.WriteUInt32((uint)asInt);
                return;

            case int asInt:
                throw new InvalidOperationException(
                    $"{command.GetType().Name}.{property.Name}: отрицательное значение {asInt} не кодируется.");

            case double asDouble:
                writer.WriteDouble(asDouble);
                return;

            case string asString:
                writer.WriteString(asString);
                return;

            case byte[] asBytes:
                writer.WriteBytes(asBytes);
                return;

            case Enum asEnum:
                WriteEnum(writer, property, command, asEnum);
                return;

            case null:
                throw new InvalidOperationException(
                    $"{command.GetType().Name}.{property.Name}: поле не задано.");

            default:
                throw new NotSupportedException(
                    $"{command.GetType().Name}.{property.Name}: тип {value.GetType().Name} в данных команды не передаётся.");
        }
    }

    public static bool TryRead(ref CommandReader reader, PropertyInfo property, BaseCommandData command,
        out string? error)
    {
        error = null;
        var name = $"{command.GetType().Name}.{property.Name}";
        var type = property.PropertyType;

        try
        {
            if (type.IsEnum)
            {
                if (!TryReadEnum(ref reader, type, name, out var enumValue, out error))
                {
                    return false;
                }

                property.SetValue(command, enumValue);
                return true;
            }

            switch (Type.GetTypeCode(type))
            {
                case TypeCode.Byte:
                {
                    if (!reader.TryReadByte(out var value))
                    {
                        error = $"{name}: данных не хватило";
                        return false;
                    }

                    property.SetValue(command, value);
                    return true;
                }

                case TypeCode.Boolean:
                {
                    if (!reader.TryReadByte(out var value))
                    {
                        error = $"{name}: данных не хватило";
                        return false;
                    }

                    property.SetValue(command, value != 0);
                    return true;
                }

                case TypeCode.UInt16:
                {
                    if (!reader.TryReadUInt16(out var value))
                    {
                        error = $"{name}: данных не хватило";
                        return false;
                    }

                    property.SetValue(command, value);
                    return true;
                }

                case TypeCode.UInt32:
                {
                    if (!reader.TryReadUInt32(out var value))
                    {
                        error = $"{name}: данных не хватило";
                        return false;
                    }

                    property.SetValue(command, value);
                    return true;
                }

                case TypeCode.Int32:
                {
                    if (!reader.TryReadUInt32(out var value))
                    {
                        error = $"{name}: данных не хватило";
                        return false;
                    }

                    if (value > int.MaxValue)
                    {
                        error = $"{name}: значение {value} больше допустимого";
                        return false;
                    }

                    property.SetValue(command, (int)value);
                    return true;
                }

                case TypeCode.Double:
                {
                    if (!reader.TryReadDouble(out var value))
                    {
                        error = $"{name}: данных не хватило";
                        return false;
                    }

                    property.SetValue(command, value);
                    return true;
                }

                case TypeCode.String:
                {
                    if (!reader.TryReadString(out var value))
                    {
                        error = $"{name}: строка не разобрана";
                        return false;
                    }

                    property.SetValue(command, value);
                    return true;
                }

                case TypeCode.Object when type == typeof(byte[]):
                {
                    if (!reader.TryReadBytes(out var value))
                    {
                        error = $"{name}: массив байтов не разобран";
                        return false;
                    }

                    property.SetValue(command, value.ToArray());
                    return true;
                }

                default:
                    error = $"{name}: тип {type.Name} в данных команды не передаётся";
                    return false;
            }
        }
        catch (Exception ex)
        {
            error = $"{name}: {ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static void WriteEnum(CommandWriter writer, PropertyInfo property, BaseCommandData command,
        Enum value)
    {
        var underlying = Enum.GetUnderlyingType(value.GetType());
        switch (Type.GetTypeCode(underlying))
        {
            case TypeCode.Byte:
                writer.WriteByte(Convert.ToByte(value, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case TypeCode.UInt16:
                writer.WriteUInt16(Convert.ToUInt16(value, System.Globalization.CultureInfo.InvariantCulture));
                return;

            case TypeCode.UInt32:
            case TypeCode.Int32:
                writer.WriteUInt32(Convert.ToUInt32(value, System.Globalization.CultureInfo.InvariantCulture));
                return;

            default:
                throw new NotSupportedException(
                    $"{command.GetType().Name}.{property.Name}: основание {underlying.Name} у перечисления не передаётся.");
        }
    }

    private static bool TryReadEnum(ref CommandReader reader, Type type, string name, out object? value,
        out string? error)
    {
        value = null;
        error = null;

        var underlying = Enum.GetUnderlyingType(type);
        switch (Type.GetTypeCode(underlying))
        {
            case TypeCode.Byte:
            {
                if (!reader.TryReadByte(out var raw))
                {
                    error = $"{name}: данных не хватило";
                    return false;
                }

                value = Enum.ToObject(type, raw);
                return true;
            }

            case TypeCode.UInt16:
            {
                if (!reader.TryReadUInt16(out var raw))
                {
                    error = $"{name}: данных не хватило";
                    return false;
                }

                value = Enum.ToObject(type, raw);
                return true;
            }

            case TypeCode.UInt32:
            case TypeCode.Int32:
            {
                if (!reader.TryReadUInt32(out var raw))
                {
                    error = $"{name}: данных не хватило";
                    return false;
                }

                value = Enum.ToObject(type, raw);
                return true;
            }

            default:
                error = $"{name}: перечисление с основанием {underlying.Name} не поддерживается";
                return false;
        }
    }
}
