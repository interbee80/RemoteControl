using System.Text;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Win32;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Devices;

/// <summary>
/// Перечисление аппаратных клавиатур и мышей через Configuration Manager — только чтение.
/// Возможности отключать устройства ввода в проекте нет намеренно: аппаратная блокировка
/// мыши и клавиатуры на удалённой машине опасна (при потере канала машина остаётся без
/// управления), поэтому её убрали полностью. Здесь остались сведения для диагностики.
/// </summary>
public sealed class DeviceController
{
    /// <summary>Код проблемы «устройство отключено» (используется при чтении состояния).</summary>
    public const int CmProbDisabled = 22;

    private readonly object _gate = new();

    /// <summary>Перечислить клавиатуры и мыши.</summary>
    public List<DeviceInfoDto> Enumerate(bool keyboards = true, bool mice = true)
    {
        var result = new List<DeviceInfoDto>();
        lock (_gate)
        {
            try
            {
                if (CfgMgr32.CM_Locate_DevNode(out var root, null, CfgMgr32.CM_LOCATE_DEVNODE_NORMAL) !=
                    CfgMgr32.CR_SUCCESS)
                {
                    Log.Warn("Не удалось получить корневой узел дерева устройств.", nameof(DeviceController));
                    return result;
                }

                VisitDevices(root, device =>
                {
                    var kind = ClassifyDevice(device.ClassGuid);
                    if (kind is null)
                    {
                        return;
                    }

                    if (kind == "keyboard" && !keyboards)
                    {
                        return;
                    }

                    if (kind == "mouse" && !mice)
                    {
                        return;
                    }

                    result.Add(device);
                }, 0);
            }
            catch (Exception ex)
            {
                Log.Error($"Перечисление устройств: {ex.Message}", nameof(DeviceController));
            }
        }

        return result;
    }

    /// <summary>Состояние устройств ввода: списки и признаки отключения (только чтение).</summary>
    public DeviceStateDto GetState()
    {
        var devices = Enumerate();
        return new DeviceStateDto
        {
            Keyboards = devices.Where(d => d.Kind == "keyboard").ToList(),
            Mice = devices.Where(d => d.Kind == "mouse").ToList(),
            DisabledDevices = devices.Where(d => d.Disabled).ToList(),
        };
    }

    /// <summary>Краткая сводка для журнала и интерфейса.</summary>
    public static string DescribeDevices(IEnumerable<DeviceInfoDto> devices)
        => Describe(devices);

    private static string Describe(IEnumerable<DeviceInfoDto> devices)
    {
        var list = devices.ToList();
        if (list.Count == 0)
        {
            return "устройства не найдены";
        }

        var builder = new StringBuilder();
        foreach (var device in list)
        {
            builder.Append(device.Kind).Append(": ").Append(device.Description);
            if (device.Disabled)
            {
                builder.Append(" (отключено)");
            }

            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }

    private static string? ClassifyDevice(string? classGuid)
    {
        if (string.IsNullOrEmpty(classGuid))
        {
            return null;
        }

        if (classGuid.Contains(CfgMgr32.KeyboardClassGuid, StringComparison.OrdinalIgnoreCase))
        {
            return "keyboard";
        }

        if (classGuid.Contains(CfgMgr32.MouseClassGuid, StringComparison.OrdinalIgnoreCase))
        {
            return "mouse";
        }

        return null;
    }

    private void VisitDevices(uint node, Action<DeviceInfoDto> visitor, int depth)
    {
        if (depth > 32)
        {
            return;
        }

        // Обход дерева: сам узел, затем дети, затем соседи.
        var info = DescribeDevice(node);
        if (info is not null)
        {
            visitor(info);
        }

        if (CfgMgr32.CM_Get_Child(out var child, node, 0) == CfgMgr32.CR_SUCCESS)
        {
            var current = child;
            while (true)
            {
                VisitDevices(current, visitor, depth + 1);
                if (CfgMgr32.CM_Get_Sibling(out var sibling, current, 0) != CfgMgr32.CR_SUCCESS)
                {
                    break;
                }

                current = sibling;
            }
        }
    }

    private DeviceInfoDto? DescribeDevice(uint node)
    {
        var instanceId = GetDeviceId(node);
        if (string.IsNullOrEmpty(instanceId))
        {
            return null;
        }

        var classGuid = GetStringProperty(node, CfgMgr32.CM_DRP_CLASSGUID);
        if (string.IsNullOrEmpty(classGuid))
        {
            return null;
        }

        var kind = ClassifyDevice(classGuid);
        if (kind is null)
        {
            return null;
        }

        var description = GetStringProperty(node, CfgMgr32.CM_DRP_DEVICEDESC) ??
                          GetStringProperty(node, CfgMgr32.CM_DRP_FRIENDLYNAME) ??
                          instanceId;

        var status = CfgMgr32.CM_Get_DevNode_Status(out var statusFlags, out var problem, node, 0);
        var disabled = status == CfgMgr32.CR_SUCCESS && problem == CmProbDisabled;

        return new DeviceInfoDto
        {
            InstanceId = instanceId,
            Description = description,
            Kind = kind,
            ClassGuid = classGuid,
            Disabled = disabled,
            Present = status == CfgMgr32.CR_SUCCESS,
            ProblemCode = status == CfgMgr32.CR_SUCCESS ? (int)problem : -1,
            Enumerator = instanceId.Contains('\\') ? instanceId[..instanceId.IndexOf('\\')] : null,
            Location = GetStringProperty(node, CfgMgr32.CM_DRP_LOCATION_INFORMATION),
        };
    }

    private static string? GetDeviceId(uint node)
    {
        var buffer = new StringBuilder(512);
        if (CfgMgr32.CM_Get_Device_ID(node, buffer, buffer.Capacity, 0) != CfgMgr32.CR_SUCCESS)
        {
            return null;
        }

        return buffer.ToString();
    }

    private static string? GetStringProperty(uint node, uint property)
    {
        var buffer = new byte[1024];
        var length = buffer.Length;
        if (CfgMgr32.CM_Get_DevNode_Registry_Property(node, property, out _, buffer, ref length, 0) !=
            CfgMgr32.CR_SUCCESS)
        {
            return null;
        }

        if (length < 2)
        {
            return null;
        }

        var text = Encoding.Unicode.GetString(buffer, 0, Math.Min(length, buffer.Length));
        return text.TrimEnd('\0');
    }

    /// <summary>Проверка доступа к дереву устройств (для диагностики).</summary>
    public bool CanEnumerateDevices()
    {
        try
        {
            if (CfgMgr32.CM_Locate_DevNode(out var root, null, CfgMgr32.CM_LOCATE_DEVNODE_NORMAL) !=
                CfgMgr32.CR_SUCCESS)
            {
                return false;
            }

            return root != 0;
        }
        catch
        {
            return false;
        }
    }
}
