using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Montage.Core.Settings;
using Montage.Windows.Interop;

namespace Montage.Windows.Security;

/// <summary>Generic, local-machine credentials named "module/key" in Windows Credential Manager.</summary>
public sealed unsafe class CredentialManagerSecretStore(string module) : ISecretStore
{
    private const int NotFound = 1168;      // ERROR_NOT_FOUND
    private const int InvalidData = 13;     // ERROR_INVALID_DATA
    private const int InvalidParameter = 87;
    internal const int MaximumBlobBytes = 2560;

    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    public string? Read(string key)
    {
        if (!NativeMethods.CredRead(Target(key), NativeMethods.CredentialTypeGeneric, 0, out var credential))
        {
            var error = Marshal.GetLastPInvokeError();
            return error == NotFound ? null : throw new CredentialStorageException(CredentialOperation.Read, error);
        }
        var blob = new Span<byte>(credential->CredentialBlob, checked((int)credential->CredentialBlobSize));
        try { return Utf8.GetString(blob); }
        catch (DecoderFallbackException error)
        {
            throw new CredentialStorageException(CredentialOperation.Read, InvalidData, error);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
            NativeMethods.CredFree(credential);
        }
    }

    public void Write(string key, string value)
    {
        if (value.Length == 0) { Remove(key); return; }
        byte[] blob;
        try { blob = Utf8.GetBytes(value); }
        catch (EncoderFallbackException error)
        {
            throw new CredentialStorageException(CredentialOperation.Save, InvalidData, error);
        }
        try
        {
            if (blob.Length > MaximumBlobBytes)
                throw new CredentialStorageException(CredentialOperation.Save, InvalidParameter);
            fixed (char* target = Target(key))
            fixed (byte* bytes = blob)
            {
                var credential = new NativeCredential
                {
                    Type = NativeMethods.CredentialTypeGeneric,
                    TargetName = target,
                    CredentialBlob = bytes,
                    CredentialBlobSize = (uint)blob.Length,
                    Persist = NativeMethods.CredentialPersistLocalMachine,
                };
                if (!NativeMethods.CredWrite(&credential, 0))
                    throw new CredentialStorageException(CredentialOperation.Save, Marshal.GetLastPInvokeError());
            }
        }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    public void Remove(string key)
    {
        if (NativeMethods.CredDelete(Target(key), NativeMethods.CredentialTypeGeneric, 0)) return;
        var error = Marshal.GetLastPInvokeError();
        if (error != NotFound) throw new CredentialStorageException(CredentialOperation.Remove, error);
    }

    private string Target(string key) => $"{module}/{key}";
}
