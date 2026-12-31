namespace ServiceMantle.ApiKey.Http;

/// <summary>Startup snapshot. Only the key digest is retained here.</summary>
public sealed class StaticCallerSource : ICallerSource
{
    private readonly IReadOnlyList<ApiCredential> _callers;

    public StaticCallerSource(IEnumerable<ApiCredential> callers, ScopeCatalog catalog)
    {
        var entries = callers.Select(c => c with { Scopes = Array.AsReadOnly(catalog.Validate(c.Scopes)) }).ToArray();
        if (entries.Any(c => string.IsNullOrWhiteSpace(c.AppId) || c.AppId.Any(char.IsControl) ||
            c.KeyHash.Length != 64 || !c.KeyHash.All(char.IsAsciiHexDigit)) ||
            entries.DistinctBy(c => c.AppId, StringComparer.OrdinalIgnoreCase).Count() != entries.Length ||
            entries.DistinctBy(c => c.KeyHash, StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
            throw new ArgumentException("Invalid or duplicate static caller.", nameof(callers));
        _callers = Array.AsReadOnly(entries);
    }

    public ValueTask<IReadOnlyList<ApiCredential>> ReadAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(_callers);
}
