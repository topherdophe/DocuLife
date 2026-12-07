using System.Text;
using System.Text.Json;
using DocuLife.Core;

namespace DocuLife.Sync.Auth;

public sealed record GoogleAccountRecord(
    string Email,
    string DisplayName,
    bool IsWorkspace,
    string EncryptedRefreshTokenBase64,
    DateTimeOffset AddedUtc,
    bool NeedsReauth);

public interface IAccountTokenStore
{
    Task<GoogleAccountRecord> AddOrUpdateAccountAsync(
        string email,
        string displayName,
        bool isWorkspace,
        string refreshToken,
        CancellationToken ct = default);

    IReadOnlyList<GoogleAccountRecord> GetAccounts();

    GoogleAccountRecord? GetAccount(string email);

    Task<string?> GetRefreshTokenAsync(string email, CancellationToken ct = default);

    Task MarkNeedsReauthAsync(string email, bool needsReauth, CancellationToken ct = default);

    Task RemoveAccountAsync(string email, CancellationToken ct = default);
}

public sealed class DpapiAccountTokenStore : IAccountTokenStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _accountsPath;
    private readonly ITokenProtector _protector;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DpapiAccountTokenStore(AppPaths paths, ITokenProtector protector)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(protector);
        _accountsPath = Path.Combine(paths.RootDirectory, "accounts.json");
        _protector = protector;
    }

    public async Task<GoogleAccountRecord> AddOrUpdateAccountAsync(
        string email,
        string displayName,
        bool isWorkspace,
        string refreshToken,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);

        string normalizedEmail = email.Trim();
        string safeDisplayName = string.IsNullOrWhiteSpace(displayName) ? normalizedEmail : displayName.Trim();

        byte[] plainBytes = Encoding.UTF8.GetBytes(refreshToken);
        byte[] cipherBytes = _protector.Protect(plainBytes);
        string cipherBase64 = Convert.ToBase64String(cipherBytes);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<GoogleAccountRecord> accounts = LoadUnlocked();
            int existingIndex = accounts.FindIndex(a => string.Equals(a.Email, normalizedEmail, StringComparison.OrdinalIgnoreCase));

            var record = new GoogleAccountRecord(
                Email: normalizedEmail,
                DisplayName: safeDisplayName,
                IsWorkspace: isWorkspace,
                EncryptedRefreshTokenBase64: cipherBase64,
                AddedUtc: existingIndex >= 0 ? accounts[existingIndex].AddedUtc : DateTimeOffset.UtcNow,
                NeedsReauth: false);

            if (existingIndex >= 0)
            {
                accounts[existingIndex] = record;
            }
            else
            {
                accounts.Add(record);
            }

            await SaveUnlockedAsync(accounts, ct).ConfigureAwait(false);
            return record;
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<GoogleAccountRecord> GetAccounts()
    {
        _gate.Wait();
        try
        {
            return LoadUnlocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public GoogleAccountRecord? GetAccount(string email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        _gate.Wait();
        try
        {
            return LoadUnlocked().FirstOrDefault(a => string.Equals(a.Email, email.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetRefreshTokenAsync(string email, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        GoogleAccountRecord? account;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            account = LoadUnlocked().FirstOrDefault(a => string.Equals(a.Email, email.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _gate.Release();
        }

        if (account is null || string.IsNullOrWhiteSpace(account.EncryptedRefreshTokenBase64))
        {
            return null;
        }

        byte[] cipherBytes = Convert.FromBase64String(account.EncryptedRefreshTokenBase64);
        byte[] plainBytes = _protector.Unprotect(cipherBytes);
        return Encoding.UTF8.GetString(plainBytes);
    }

    public async Task MarkNeedsReauthAsync(string email, bool needsReauth, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<GoogleAccountRecord> accounts = LoadUnlocked();
            int idx = accounts.FindIndex(a => string.Equals(a.Email, email.Trim(), StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return;
            }

            accounts[idx] = accounts[idx] with { NeedsReauth = needsReauth };
            await SaveUnlockedAsync(accounts, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAccountAsync(string email, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<GoogleAccountRecord> accounts = LoadUnlocked();
            int removed = accounts.RemoveAll(a => string.Equals(a.Email, email.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                await SaveUnlockedAsync(accounts, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<GoogleAccountRecord> LoadUnlocked()
    {
        if (!File.Exists(_accountsPath))
        {
            return [];
        }

        string json = File.ReadAllText(_accountsPath);
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<GoogleAccountRecord>>(json, SerializerOptions) ?? [];
    }

    private async Task SaveUnlockedAsync(List<GoogleAccountRecord> accounts, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(_accountsPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{_accountsPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(accounts, SerializerOptions);
            await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
            File.Move(tempPath, _accountsPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
