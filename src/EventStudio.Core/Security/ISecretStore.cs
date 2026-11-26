namespace EventStudio.Core.Security;

/// <summary>Named secrets encrypted at rest (SEC-09). Implemented by <c>EventStudio.Data.SecretStore</c> (DPAPI).</summary>
public interface ISecretStore
{
    /// <summary>Returns the stored secret, creating and saving it with <paramref name="create"/> on first use.</summary>
    byte[] GetOrCreate(string name, Func<byte[]> create);

    void Set(string name, byte[] value);
}
