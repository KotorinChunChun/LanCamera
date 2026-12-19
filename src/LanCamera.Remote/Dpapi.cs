using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LanCamera.Remote;

/// <summary>Windows DPAPI (current user). The purpose string is mixed in as entropy.</summary>
internal static partial class Dpapi
{
    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [LibraryImport("crypt32.dll", EntryPoint = "CryptProtectData", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [LibraryImport("crypt32.dll", EntryPoint = "CryptUnprotectData", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr mem);

    public static byte[] Protect(ReadOnlySpan<byte> plaintext, string purpose) => Run(plaintext, Entropy(purpose), protect: true);

    public static byte[] Unprotect(ReadOnlySpan<byte> data, string purpose) => Run(data, Entropy(purpose), protect: false);

    private static byte[] Entropy(string purpose) => Encoding.UTF8.GetBytes("LanCamera/" + purpose);

    private static unsafe byte[] Run(ReadOnlySpan<byte> input, byte[] entropy, bool protect)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI requires Windows.");
        fixed (byte* pIn = input)
        fixed (byte* pEntropy = entropy)
        {
            var inBlob = new DataBlob { Size = input.Length, Data = (IntPtr)pIn };
            var entropyBlob = new DataBlob { Size = entropy.Length, Data = (IntPtr)pEntropy };
            DataBlob outBlob;
            var ok = protect
                ? CryptProtectData(ref inBlob, "LanCamera", ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);
            if (!ok) throw new CryptographicException(Marshal.GetLastPInvokeError());
            try
            {
                var result = new byte[outBlob.Size];
                new ReadOnlySpan<byte>((void*)outBlob.Data, outBlob.Size).CopyTo(result);
                CryptographicOperations.ZeroMemory(new Span<byte>((void*)outBlob.Data, outBlob.Size));
                return result;
            }
            finally
            {
                LocalFree(outBlob.Data);
            }
        }
    }

    /// <summary>Writes protected bytes via a temp file and atomic replace.</summary>
    public static void WriteFile(string path, ReadOnlySpan<byte> plaintext, string purpose)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, Protect(plaintext, purpose));
        LanCamera.Core.AtomicFile.Replace(tmp, path);
    }
}
