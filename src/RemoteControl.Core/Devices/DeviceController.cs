using System.Drawing;
using System.Text;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol;
using RemoteControl.Core.Win32;

namespace RemoteControl.Core.Devices;

/// <summary>
/// Включение и отключение аппаратных клавиатур и мышей через Configuration Manager.
/// Аналог «Отключить устройство» в Диспетчере устройств, но по команде оператора.
/// Требует прав SYSTEM/администратора.
/// </summary>
public sealed class DeviceController
{
    /// <summary>Код проблемы «устройство отключено».</summary>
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

    /// <summary>Включить или отключить устройства.</summary>
    public (bool Success, List<string> Errors, List<string> Affected) SetEnabled(bool enable, bool keyboards,
        bool mice, IEnumerable<string>? instanceIds = null)
    {
        var errors = new List<string>();
        var affected = new List<string>();
        var targets = new HashSet<string>(instanceIds ?? [], StringComparer.OrdinalIgnoreCase);

        lock (_gate)
        {
            if (CfgMgr32.CM_Locate_DevNode(out var root, null, CfgMgr32.CM_LOCATE_DEVNODE_NORMAL) !=
                CfgMgr32.CR_SUCCESS)
            {
                errors.Add("Не удалось получить корневой узел дерева устройств.");
                return (false, errors, affected);
            }

            var devices = new List<DeviceInfoDto>();
            VisitDevices(root, devices.Add, 0);

            foreach (var device in devices)
            {
                var kind = ClassifyDevice(device.ClassGuid);
                if (kind is null)
                {
                    continue;
                }

                if (targets.Count > 0)
                {
                    if (!targets.Contains(device.InstanceId))
                    {
                        continue;
                    }
                }
                else if ((kind == "keyboard" && !keyboards) || (kind == "mouse" && !mice))
                {
                    continue;
                }

                if (device.Disabled == !enable)
                {
                    continue; // уже в нужном состоянии
                }

                if (CfgMgr32.CM_Locate_DevNode(out var devInst, device.InstanceId,
                        CfgMgr32.CM_LOCATE_DEVNODE_NORMAL) != CfgMgr32.CR_SUCCESS)
                {
                    errors.Add($"{device.Description}: устройство не найдено ({device.InstanceId}).");
                    continue;
                }

                var code = enable
                    ? CfgMgr32.CM_Enable_DevNode(devInst, 0)
                    : CfgMgr32.CM_Disable_DevNode(devInst, 0);

                if (code == CfgMgr32.CR_SUCCESS)
                {
                    affected.Add(device.InstanceId);
                    Log.Info($"{(enable ? "Включено" : "Отключено")} устройство: {device.Description} " +
                             $"[{device.InstanceId}]", nameof(DeviceController));
                }
                else
                {
                    var message =
                        $"{device.Description}: {(enable ? "включение" : "отключение")} не удалось — {CfgMgr32.Describe(code)}";
                    errors.Add(message);
                    Log.Warn(message, nameof(DeviceController));
                }
            }
        }

        return (errors.Count == 0, errors, affected);
    }

    /// <summary>Включить все ранее отключённые этим приложением устройства.</summary>
    public (bool Success, List<string> Errors) Restore(IEnumerable<string> instanceIds)
    {
        var ids = instanceIds.ToList();
        if (ids.Count == 0)
        {
            return (true, []);
        }

        var (success, errors, _) = SetEnabled(true, true, true, ids);
        return (success, errors);
    }

    public DeviceStateDto GetState(IEnumerable<string>? lockedIds = null)
    {
        var devices = Enumerate();
        var locked = new HashSet<string>(lockedIds ?? [], StringComparer.OrdinalIgnoreCase);
        var state = new DeviceStateDto
        {
            Keyboards = devices.Where(d => d.Kind == "keyboard").ToList(),
            Mice = devices.Where(d => d.Kind == "mouse").ToList(),
            DisabledDevices = devices.Where(d => d.Disabled).ToList(),
        };

        state.KeyboardDisabled = state.Keyboards.Any(d => d.Disabled && (locked.Count == 0 || locked.Contains(d.InstanceId)));
        state.MouseDisabled = state.Mice.Any(d => d.Disabled && (locked.Count == 0 || locked.Contains(d.InstanceId)));
        state.AnyDisabled = locked.Count > 0 || devices.Any(d => d.Disabled);
        return state;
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

    /// <summary>Краткая сводка для журнала и интерфейса.</summary>
    public static string DescribeDevices(IEnumerable<DeviceInfoDto> devices)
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

    /// <summary>Проверка возможности управлять устройствами (права).</summary>
    public bool CanManageDevices()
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
