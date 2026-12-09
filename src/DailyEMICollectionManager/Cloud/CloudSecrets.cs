using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DailyEMICollectionManager;

/// <summary>Windows DPAPI. The business data is shared by every Windows user of this PC, so the machine scope is used.</summary>
internal static class Dpapi
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DailyEMICollectionManager.OnlineBackup.v1");
    private const int UiForbidden = 1, LocalMachine = 4;

    public static byte[] Protect(byte[] data) => Transform(data, true);
    public static byte[] Unprotect(byte[] data) => Transform(data, false);

    private static byte[] Transform(byte[] data, bool protect)
    {
        var input = Blob(data, out var inputMemory);
        var entropy = Blob(Entropy, out var entropyMemory);
        var output = new DataBlob();
        try
        {
            bool ok = protect
                ? CryptProtectData(ref input, "Daily EMI Collection Manager", ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden | LocalMachine, ref output)
                : CryptUnprotectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output);
            if (!ok) throw new CryptographicException(Marshal.GetLastWin32Error());
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            Marshal.FreeHGlobal(inputMemory);
            Marshal.FreeHGlobal(entropyMemory);
        }
    }

    private static DataBlob Blob(byte[] bytes, out IntPtr memory)
    {
        memory = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
        Marshal.Copy(bytes, 0, memory, bytes.Length);
        return new DataBlob { Size = bytes.Length, Data = memory };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob input, string? description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}

internal sealed record GoogleToken(string RefreshToken, string Email);

/// <summary>
/// The Google refresh token and the backup encryption key. Both are protected with DPAPI and kept in their own
/// files beside the business data, never inside the business database or any backup.
/// </summary>
internal sealed class CloudSecrets(string folder)
{
    private string TokenFile => Path.Combine(folder, "google-account.bin");
    private string KeyFile => Path.Combine(folder, "backup-key.bin");

    public GoogleToken? LoadToken()
    {
        var bytes = Read(TokenFile);
        if (bytes is null) return null;
        try { return JsonSerializer.Deserialize<GoogleToken>(bytes); }
        catch (JsonException) { return null; }
    }

    public void SaveToken(GoogleToken token) => Write(TokenFile, JsonSerializer.SerializeToUtf8Bytes(token));
    public void DeleteToken() => File.Delete(TokenFile);

    public byte[]? LoadKey()
    {
        var key = Read(KeyFile);
        return key is { Length: 32 } ? key : null;
    }

    public void SaveKey(byte[] key) => Write(KeyFile, key);

    private byte[]? Read(string path)
    {
        try { return Dpapi.Unprotect(File.ReadAllBytes(path)); }
        catch (Exception error) when (error is IOException or CryptographicException or UnauthorizedAccessException) { return null; }
    }

    private void Write(string path, byte[] plain)
    {
        Directory.CreateDirectory(folder);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, Dpapi.Protect(plain));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
