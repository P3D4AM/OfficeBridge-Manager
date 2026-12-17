using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OfficeBridgeManager.Core.Abstractions;

namespace OfficeBridgeManager.Infrastructure.Crypto;

/// <summary>
/// DPAPI (LocalMachine scope) secret storage in secrets.dat.
/// The same blob can be decrypted by the interactive administrator app and by
/// the SYSTEM scheduled task. On non-Windows platforms this store is unusable
/// by design (tests provide an in-memory fake).
/// </summary>
public sealed class DpapiSecretStore : ISecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("OfficeBridge.Manager.SecretEntropy.v1");

    private readonly string _storePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, string>? _cache;

    public DpapiSecretStore(IPathProvider paths)
    {
        _storePath = paths.SecretsFilePath;
    }

    public async Task SaveSecretAsync(string key, string? value, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ذخیره‌ی رمز فقط روی ویندوز (DPAPI) امکان‌پذیر است.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var store = await LoadAsync(ct).ConfigureAwait(false);
            if (value is null)
            {
                store.Remove(key);
            }
            else
            {
                var blob = ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(value),
                    Entropy,
                    DataProtectionScope.LocalMachine);
                store[key] = Convert.ToBase64String(blob);
            }

            await PersistAsync(store, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetSecretAsync(string key, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cache is null)
            {
                _cache = await LoadAsync(ct).ConfigureAwait(false);
            }

            if (!_cache.TryGetValue(key, out var blobText))
            {
                return null;
            }

            try
            {
                var blob = Convert.FromBase64String(blobText);
                var plain = ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.LocalMachine);
                return Encoding.UTF8.GetString(plain);
            }
            catch (CryptographicException)
            {
                // Blob not decryptable in this context — treat as absent.
                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteSecretAsync(string key, CancellationToken ct)
    {
        await SaveSecretAsync(key, null, ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, string>> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_storePath))
        {
            return new Dictionary<string, string>();
        }

        try
        {
            await using var stream = File.Open(_storePath, FileMode.Open, FileAccess.Read);
            return await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(stream, cancellationToken: ct)
                .ConfigureAwait(false) ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    private async Task PersistAsync(Dictionary<string, string> store, CancellationToken ct)
    {
        _cache = store;
        Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
        var temp = _storePath + ".tmp";
        await using (var stream = File.Open(temp, FileMode.Create, FileAccess.Write))
        {
            await JsonSerializer.SerializeAsync(stream, store, cancellationToken: ct).ConfigureAwait(false);
        }

        File.Move(temp, _storePath, overwrite: true);
        _cache = store;
    }
}
