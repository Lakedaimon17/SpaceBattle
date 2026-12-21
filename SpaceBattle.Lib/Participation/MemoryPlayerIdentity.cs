using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace SpaceBattle.Lib;

internal sealed class MemoryPlayerIdentity : IPlayerIdentity
{
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;
    private const int Iterations = 600_000;

    private sealed record Account(string? PlayerId, byte[] Salt, byte[] Key);

    private readonly ConcurrentDictionary<string, Account> _accounts = new(StringComparer.Ordinal);
    private readonly Account _unknown = new(null, new byte[SaltBytes], new byte[KeyBytes]);

    public string Register(string login, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = new byte[KeyBytes];
        Derive(password, salt, key);
        var id = Guid.NewGuid().ToString("N");
        if (!_accounts.TryAdd(login, new Account(id, salt, key)))
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidOperationException("The login is already registered.");
        }
        return id;
    }

    public string? Verify(string login, string password)
    {
        // Use the same derivation and comparison for an unknown login.
        var account = _accounts.GetValueOrDefault(login, _unknown);
        Span<byte> candidate = stackalloc byte[KeyBytes];
        try
        {
            Derive(password, account.Salt, candidate);
            return CryptographicOperations.FixedTimeEquals(candidate, account.Key) ? account.PlayerId : null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(candidate);
        }
    }

    private static void Derive(string password, byte[] salt, Span<byte> key) =>
        Rfc2898DeriveBytes.Pbkdf2(password.AsSpan(), salt, key, Iterations, HashAlgorithmName.SHA256);
}
