using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LanCamera.Transport;

/// <summary>Protects secrets at rest. Implementations must provide confidentiality and integrity.</summary>
public interface ISecretProtector
{
    byte[] Protect(ReadOnlySpan<byte> plaintext);

    /// <summary>Returns the plaintext, or throws <see cref="CryptographicException"/> if the data was tampered with.</summary>
    byte[] Unprotect(ReadOnlySpan<byte> protectedData);
}

/// <summary>Windows DPAPI, current-user scope. The purpose string is used as additional entropy.</summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private readonly byte[] _entropy;

    public DpapiSecretProtector(string purpose)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);
        _entropy = Encoding.UTF8.GetBytes("LanCamera/" + purpose);
    }

    public byte[] Protect(ReadOnlySpan<byte> plaintext) => Dpapi.Run(plaintext, _entropy, protect: true);

    public byte[] Unprotect(ReadOnlySpan<byte> protectedData) => Dpapi.Run(protectedData, _entropy, protect: false);
}

/// <summary>In-process AES-GCM protector with a random key. For tests only: data cannot be read by another process.</summary>
public sealed class EphemeralSecretProtector : ISecretProtector
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[12 + plaintext.Length + 16];
        RandomNumberGenerator.Fill(output.AsSpan(0, 12));
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(output.AsSpan(0, 12), plaintext, output.AsSpan(12, plaintext.Length), output.AsSpan(12 + plaintext.Length));
        return output;
    }

    public byte[] Unprotect(ReadOnlySpan<byte> protectedData)
    {
        if (protectedData.Length < 28)
        {
            throw new CryptographicException("Protected data is too short.");
        }
        var length = protectedData.Length - 28;
        var output = new byte[length];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(protectedData[..12], protectedData.Slice(12, length), protectedData[^16..], output);
        return output;
    }
}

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

    public static unsafe byte[] Run(ReadOnlySpan<byte> input, byte[] entropy, bool protect)
    {
        fixed (byte* pIn = input)
        fixed (byte* pEntropy = entropy)
        {
            var inBlob = new DataBlob { Size = input.Length, Data = (IntPtr)pIn };
            var entropyBlob = new DataBlob { Size = entropy.Length, Data = (IntPtr)pEntropy };
            DataBlob outBlob;
            var ok = protect
                ? CryptProtectData(ref inBlob, "LanCamera", ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);
            if (!ok)
            {
                throw new CryptographicException(Marshal.GetLastPInvokeError());
            }
            try
            {
                var result = new byte[outBlob.Size];
                new ReadOnlySpan<byte>((void*)outBlob.Data, outBlob.Size).CopyTo(result);
                if (!protect)
                {
                    CryptographicOperations.ZeroMemory(new Span<byte>((void*)outBlob.Data, outBlob.Size));
                }
                return result;
            }
            finally
            {
                LocalFree(outBlob.Data);
            }
        }
    }
}
