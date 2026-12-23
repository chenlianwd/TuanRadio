using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

// Explicit cleanup needs a durable result without reading the old credentials.
public interface ICredentialCleanup
{
    bool TryDeleteCredentials(params string[] services);
}

public interface ISecureStorage
{
    Task SaveApiKeyAsync(string service, string apiKey);
    Task<string?> GetApiKeyAsync(string service);
    void DeleteApiKey(string service);
}
