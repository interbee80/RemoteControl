using System.Security.Cryptography;

namespace RemoteControl.Core.Security;

/// <summary>
/// Обёртка над DPAPI (crypt32) для защиты секретов на диске.
/// P/Invoke вместо пакета System.Security.Cryptography.ProtectedData —
/// проект собирается без NuGet и без интернета.
/// </summary>
public static class Dpapi
{
    private const uint CryptprotectUiForbidden = 0x1;
    private const uint CryptprotectLocalMachine = 0x4;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public IntPtr PbData;
    }

    [System.Runtime.InteropServices.DllImport("crypt32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [System.Runtime.InteropServices.DllImport("crypt32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>Зашифровать данные. machineScope=true — ключ привязан к машине (для службы).</summary>
    public static byte[] Protect(byte[] plain, bool machineScope = false)
        => Transform(plain, protect: true, machineScope);

    /// <summary>Расшифровать данные.</summary>
    public static byte[] Unprotect(byte[] cipher, bool machineScope = false)
        => Transform(cipher, protect: false, machineScope);

    public static bool TryUnprotect(byte[] cipher, out byte[] plain, bool machineScope = false)
    {
        try
        {
            plain = Unprotect(cipher, machineScope);
            return true;
        }
        catch
        {
            plain = [];
            return false;
        }
    }

    private static byte[] Transform(byte[] input, bool protect, bool machineScope)
    {
        if (input.Length == 0)
        {
            return [];
        }

        var inputBlob = new DataBlob();
        var outputBlob = new DataBlob();
        var inputHandle = System.Runtime.InteropServices.Marshal.AllocHGlobal(input.Length);
        try
        {
            System.Runtime.InteropServices.Marshal.Copy(input, 0, inputHandle, input.Length);
            inputBlob.CbData = input.Length;
            inputBlob.PbData = inputHandle;

            var flags = CryptprotectUiForbidden | (machineScope ? CryptprotectLocalMachine : 0u);
            bool ok;
            if (protect)
            {
                ok = CryptProtectData(ref inputBlob, "RemoteControl", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, flags,
                    out outputBlob);
            }
            else
            {
                ok = CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, flags,
                    out outputBlob);
            }

            if (!ok)
            {
                var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                throw new CryptographicException($"DPAPI {(protect ? "шифрование" : "расшифровка")} не удалась, код {error}.");
            }

            var result = new byte[outputBlob.CbData];
            System.Runtime.InteropServices.Marshal.Copy(outputBlob.PbData, result, 0, outputBlob.CbData);
            return result;
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(inputHandle);
            if (outputBlob.PbData != IntPtr.Zero)
            {
                LocalFree(outputBlob.PbData);
            }
        }
    }
}
