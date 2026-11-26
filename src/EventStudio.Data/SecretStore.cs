using System.Security.Cryptography;
using System.Text.Json;
using EventStudio.Core.Security;

namespace EventStudio.Data;

/// <summary>
/// Small named-secret store in <c>secrets.bin</c> (SEC-09). On Windows the file is encrypted with DPAPI
/// (LocalMachine scope: the data folder is shared by all users of the PC). On other OSes (dev/CI only)
/// it is stored unencrypted.
/// </summary>
public sealed class SecretStore(string path) : ISecretStore
{
    private static readonly byte[] Entropy = "EventStudio.secrets.v1"u8.ToArray();
    private readonly Lock _lock = new();
    private Dictionary<string, string>? _cache;

    public string Path { get; } = path;

    /// <summary>Returns the secret, creating a random one of <paramref name="sizeBytes"/> on first use.</summary>
    public byte[] GetOrCreateKey(string name, int sizeBytes = 32)
    {
        lock (_lock)
        {
            var all = Load();
            if (all.TryGetValue(name, out var b64)) return Convert.FromBase64String(b64);
            var key = RandomNumberGenerator.GetBytes(sizeBytes);
            all[name] = Convert.ToBase64String(key);
            Save(all);
            return key;
        }
    }

    public byte[] GetOrCreate(string name, Func<byte[]> create)
    {
        lock (_lock)
        {
            var all = Load();
            if (all.TryGetValue(name, out var b64)) return Convert.FromBase64String(b64);
            var value = create();
            all[name] = Convert.ToBase64String(value);
            Save(all);
            return value;
        }
    }

    public void Set(string name, byte[] value)
    {
        lock (_lock)
        {
            var all = Load();
            all[name] = Convert.ToBase64String(value);
            Save(all);
        }
    }

    /// <summary>Replaces a key (e.g. "regenerate all links").</summary>
    public void Rotate(string name, int sizeBytes = 32)
    {
        lock (_lock)
        {
            var all = Load();
            all[name] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(sizeBytes));
            Save(all);
        }
    }

    private Dictionary<string, string> Load()
    {
        if (_cache is not null) return _cache;
        if (!File.Exists(Path)) return _cache = [];
        var bytes = File.ReadAllBytes(Path);
        if (OperatingSystem.IsWindows())
        {
            bytes = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.LocalMachine);
        }
        return _cache = JsonSerializer.Deserialize<Dictionary<string, string>>(bytes) ?? [];
    }

    private void Save(Dictionary<string, string> all)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(all);
        if (OperatingSystem.IsWindows())
        {
            bytes = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.LocalMachine);
        }
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var tmp = Path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, Path, overwrite: true);
        _cache = all;
    }
}
