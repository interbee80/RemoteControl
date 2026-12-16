using System.Runtime.InteropServices;
using System.Text;

namespace RemoteControl.Core.Win32;

/// <summary>cfgmgr32.dll: включение и отключение аппаратных устройств (мышь, клавиатура).</summary>
public static class CfgMgr32
{
    private const string Dll = "cfgmgr32.dll";

    public const int CR_SUCCESS = 0x00000000;
    public const int CR_ACCESS_DENIED = 0x00000033;
    public const int CR_NO_SUCH_DEVINST = 0x0000000D;
    public const int CR_REMOVE_VETOED = 0x00000017;
    public const int CR_NO_SUCH_VALUE = 0x00000025;
    public const int CR_REGISTRY_ERROR = 0x00000013;
    public const int CR_BUFFER_SMALL = 0x0000001A;
    public const int CR_INVALID_DEVNODE = 0x00000015;
    public const int CR_OUT_OF_MEMORY = 0x00000002;

    public const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
    public const uint CM_LOCATE_DEVNODE_PHANTOM = 0x00000001;
    public const uint CM_LOCATE_DEVNODE_CANCELREMOVE = 0x00000002;
    public const uint CM_LOCATE_DEVNODE_NOVALIDATION = 0x00000004;

    // Свойства узла устройства (cfgmgr32.h).
    public const uint CM_DRP_DEVICEDESC = 0x00000001;
    public const uint CM_DRP_SERVICE = 0x00000005;
    public const uint CM_DRP_CLASS = 0x00000008;
    public const uint CM_DRP_CLASSGUID = 0x00000009;
    public const uint CM_DRP_DRIVER = 0x0000000A;
    public const uint CM_DRP_FRIENDLYNAME = 0x0000000D;
    public const uint CM_DRP_LOCATION_INFORMATION = 0x0000000E;
    public const uint CM_DRP_ENUMERATOR_NAME = 0x00000017;

    // Статус узла устройства.
    public const uint DN_HAS_PROBLEM = 0x00000400;
    public const uint DN_DRIVER_LOADED = 0x00000200;
    public const uint DN_STARTED = 0x00000008;
    public const uint DN_DISABLEABLE = 0x00002000;
    public const uint DN_NT_ENUMERATOR = 0x00008000;
    public const uint DN_ROOT_ENUMERATED = 0x00000001;

    public const uint CM_DISABLE_UI_NOT_OK = 0x00000000;
    public const uint CM_DISABLE_POLITE = 0x00000000;
    public const uint CM_DISABLE_ABSOLUTE = 0x00000001;

    /// <summary>Класс устройств «Клавиатуры».</summary>
    public const string KeyboardClassGuid = "{4D36E96B-E325-11CE-BFC1-08002BE10318}";

    /// <summary>Класс устройств «Мыши и иные указывающие устройства».</summary>
    public const string MouseClassGuid = "{4D36E96F-E325-11CE-BFC1-08002BE10318}";

    [DllImport(Dll, CharSet = CharSet.Unicode)]
    public static extern int CM_Locate_DevNode(out uint pdnDevInst, string? pDeviceID, uint ulFlags);

    [DllImport(Dll)]
    public static extern int CM_Get_Child(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport(Dll)]
    public static extern int CM_Get_Sibling(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport(Dll)]
    public static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int CM_Get_Device_ID(uint dnDevInst, StringBuilder buffer, int bufferLen, uint ulFlags);

    [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int CM_Get_Device_ID_Size(out int pulLen, uint dnDevInst, uint ulFlags);

    [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int CM_Get_DevNode_Registry_Property(uint dnDevInst, uint ulProperty,
        out uint pulRegDataType, byte[]? buffer, ref int pulLength, uint ulFlags);

    [DllImport(Dll, SetLastError = true)]
    public static extern int CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst,
        uint ulFlags);

    [DllImport(Dll, SetLastError = true)]
    public static extern int CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport(Dll, SetLastError = true)]
    public static extern int CM_Enable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport(Dll, SetLastError = true)]
    public static extern int CM_Setup_DevNode(uint dnDevInst, uint ulFlags);

    public const uint CM_SETUP_DEVNODE_RESET = 0x00000004;

    [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int CM_Get_Class_Name(uint ulClassGuid, StringBuilder buffer, ref int pulLength, uint flags);

    public static string Describe(int configRet) => configRet switch
    {
        CR_SUCCESS => "успешно",
        CR_ACCESS_DENIED => "доступ запрещён (нужны права SYSTEM/администратора)",
        CR_NO_SUCH_DEVINST => "устройство не найдено",
        CR_REMOVE_VETOED => "операция отклонена драйвером или политикой",
        CR_NO_SUCH_VALUE => "свойство отсутствует",
        CR_REGISTRY_ERROR => "ошибка реестра",
        CR_INVALID_DEVNODE => "некорректный узел устройства",
        CR_OUT_OF_MEMORY => "недостаточно памяти",
        _ => $"код CONFIGRET 0x{configRet:X8}",
    };
}
