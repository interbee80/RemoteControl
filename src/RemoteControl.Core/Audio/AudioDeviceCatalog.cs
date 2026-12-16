using System.Runtime.InteropServices;
using Microsoft.Win32;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Audio;

/// <summary>Перечисление звуковых устройств через WASAPI и чтение имён из реестра.</summary>
public static class AudioDeviceCatalog
{
    public static List<AudioDeviceDto> Enumerate()
    {
        var result = new List<AudioDeviceDto>();
        var initialized = false;
        try
        {
            var hr = WasapiInterop.CoInitializeEx(IntPtr.Zero, WasapiInterop.COINIT_MULTITHREADED);
            initialized = hr >= 0 || hr == unchecked((int)WasapiInterop.RPC_E_CHANGED_MODE);

            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            AddDevices(enumerator, WasapiInterop.eRender, "render", result);
            AddDevices(enumerator, WasapiInterop.eCapture, "capture", result);

            // Отмечаем устройства по умолчанию.
            foreach (var (flow, kind) in new[] { (WasapiInterop.eRender, "render"), (WasapiInterop.eCapture, "capture") })
            {
                if (enumerator.GetDefaultAudioEndpoint(flow, WasapiInterop.eMultimedia, out var device) == 0)
                {
                    var id = device.GetId(out var deviceId) == 0 ? deviceId : null;
                    var match = result.FirstOrDefault(d => d.Kind == kind && d.Id == id);
                    if (match is not null)
                    {
                        match.IsDefault = true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Перечисление звуковых устройств: {ex.Message}", nameof(AudioDeviceCatalog));
        }
        finally
        {
            if (initialized)
            {
                WasapiInterop.CoUninitialize();
            }
        }

        return result;
    }

    private static void AddDevices(IMMDeviceEnumerator enumerator, int flow, string kind, List<AudioDeviceDto> result)
    {
        if (enumerator.EnumAudioEndpoints(flow, WasapiInterop.DEVICE_STATE_ACTIVE, out var collection) != 0)
        {
            return;
        }

        if (collection.GetCount(out var count) != 0)
        {
            return;
        }

        for (var i = 0; i < count && i < 64; i++)
        {
            if (collection.Item(i, out var device) != 0)
            {
                continue;
            }

            if (device.GetId(out var id) != 0 || string.IsNullOrEmpty(id))
            {
                continue;
            }

            result.Add(new AudioDeviceDto
            {
                Id = id,
                Name = GetFriendlyName(id) ?? id,
                Kind = kind,
                IsLoopbackCapable = kind == "render",
            });
        }
    }

    /// <summary>
    /// Дружественное имя устройства: читается из реестра MMDevices по GUID конечной точки,
    /// чтобы не подключать PROPVARIANT-интероп.
    /// </summary>
    public static string? GetFriendlyName(string endpointId)
    {
        try
        {
            var dot = endpointId.IndexOf('.');
            if (dot < 0 || dot + 1 >= endpointId.Length)
            {
                return null;
            }

            var guid = endpointId[(dot + 1)..];
            var kind = guid.Contains("{0.0.1.00000000}") ? "Capture" : "Render";
            // Тип конечной точки различаем по префиксу: {0.0.0.xxx} — вывод, {0.0.1.xxx} — ввод.
            kind = endpointId.StartsWith("{0.0.1", StringComparison.OrdinalIgnoreCase) ? "Capture" : "Render";

            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{kind}\{guid}\Properties");
            if (key?.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") is string name &&
                !string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }
        catch
        {
            // имя — необязательная информация
        }

        return null;
    }
}
