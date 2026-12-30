using Montage.Core.Settings;

namespace Montage.Core.Tests;

public sealed class MemorySecretStore : ISecretStore
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    public bool FailRead { get; set; }
    public bool FailWrite { get; set; }
    public bool FailRemove { get; set; }
    /// <summary>Writes report success but keep the old value.</summary>
    public bool IgnoreWrites { get; set; }

    public string? Read(string key)
    {
        if (FailRead) throw new CredentialStorageException(CredentialOperation.Read, 5);
        lock (Values) return Values.GetValueOrDefault(key);
    }

    public void Write(string key, string value)
    {
        if (FailWrite) throw new CredentialStorageException(CredentialOperation.Save, 5);
        if (IgnoreWrites) return;
        if (value.Length == 0) { Remove(key); return; }
        lock (Values) Values[key] = value;
    }

    public void Remove(string key)
    {
        if (FailRemove) throw new CredentialStorageException(CredentialOperation.Remove, 5);
        lock (Values) Values.Remove(key);
    }
}
