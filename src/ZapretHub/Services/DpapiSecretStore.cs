using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ZapretHub.Services;

public static class DpapiSecretStore
{
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    private static string SecretsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ZapretHub",
        "secrets.dat");

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static void SaveProxyUri(string uri)
    {
        var dir = Path.GetDirectoryName(SecretsPath)!;
        Directory.CreateDirectory(dir);
        if (string.IsNullOrWhiteSpace(uri))
        {
            if (File.Exists(SecretsPath)) File.Delete(SecretsPath);
            return;
        }

        var plain = Encoding.UTF8.GetBytes(uri.Trim());
        var encrypted = Protect(plain);
        File.WriteAllBytes(SecretsPath, encrypted);
    }

    public static string LoadProxyUri()
    {
        if (!File.Exists(SecretsPath)) return "";
        try
        {
            var encrypted = File.ReadAllBytes(SecretsPath);
            var plain = Unprotect(encrypted);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return "";
        }
    }

    private static byte[] Protect(byte[] data)
    {
        var inHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var inBlob = new DataBlob { cbData = data.Length, pbData = inHandle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref inBlob, "ZapretHub", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
                throw new InvalidOperationException($"DPAPI CryptProtectData failed: {Marshal.GetLastWin32Error()}");
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            inHandle.Free();
        }
    }

    private static byte[] Unprotect(byte[] data)
    {
        var inHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var inBlob = new DataBlob { cbData = data.Length, pbData = inHandle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
                throw new InvalidOperationException($"DPAPI CryptUnprotectData failed: {Marshal.GetLastWin32Error()}");
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            inHandle.Free();
        }
    }
}
