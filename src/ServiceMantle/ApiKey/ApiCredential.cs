using System.Security.Cryptography;
using System.Text;

namespace ServiceMantle.ApiKey;

/// <summary>One caller in a target service. The digest is never returned in management projections.</summary>
public sealed record ApiCredential(
    string AppId, string KeyHash, IReadOnlyList<string> Scopes,
    bool Enabled = true, DateTimeOffset? ExpiresAt = null, string? Note = null)
{
    public static string GenerateKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public static string Digest(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    public override string ToString() => AppId;

    /// <summary>Reject ambiguous credentials, including collisions with disabled records.</summary>
    public static ApiCredential? Match(IEnumerable<ApiCredential> callers, string key, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 1024 || key.Contains(',') || key.Any(char.IsControl))
            return null;
        var digest = Convert.FromHexString(Digest(key));
        ApiCredential? match = null;
        Span<byte> expected = stackalloc byte[32];
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var caller in callers)
        {
            if (string.IsNullOrWhiteSpace(caller.AppId) || caller.AppId.Any(char.IsControl) || !ids.Add(caller.AppId))
                return null;
            if (caller.KeyHash.Length != 64 ||
                Convert.FromHexString(caller.KeyHash, expected, out _, out _) != System.Buffers.OperationStatus.Done)
                throw new InvalidOperationException("Invalid API key digest.");
            if (!CryptographicOperations.FixedTimeEquals(digest, expected)) continue;
            if (match is not null) return null;
            match = caller;
        }
        return match is { Enabled: true } && !string.IsNullOrWhiteSpace(match.AppId) &&
            (match.ExpiresAt is null || now < match.ExpiresAt) ? match : null;
    }
}
