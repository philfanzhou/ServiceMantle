namespace ServiceMantle.ApiKey;

/// <summary>Stores must compare the revision and commit the change and audit together.
/// Deletion must suppress any static predecessor. An absent expected revision means create only.</summary>
public interface ICallerStore : ICallerSource
{
    ValueTask<CallerVersion?> FindAsync(string appId, CancellationToken ct);
    ValueTask<bool> TryCommitAsync(CallerChange change, CancellationToken ct);
}

public sealed record CallerSummary(string AppId, IReadOnlyList<string> Scopes, bool Enabled,
    DateTimeOffset? ExpiresAt, string? Note);

public sealed record CallerVersion(ApiCredential Credential, string Revision);
public sealed record CallerChange(string AppId, string? ExpectedRevision, ApiCredential? Replacement,
    string Actor, string Action, DateTimeOffset At);

/// <summary>Host-owned operator authorization must precede these management commands.</summary>
public sealed class CallerManager(ICallerStore store, ScopeCatalog catalog, TimeProvider clock)
{
    private static CallerSummary Summary(ApiCredential entry) =>
        new(entry.AppId, entry.Scopes.ToArray(), entry.Enabled, entry.ExpiresAt, entry.Note);

    public async Task<IReadOnlyList<CallerSummary>> ListAsync(CancellationToken ct = default) =>
        (await store.ReadAsync(ct).ConfigureAwait(false)).Select(Summary).ToArray();

    public async Task<CallerSummary> GetAsync(string appId, CancellationToken ct = default) =>
        Summary((await FindAsync(appId, ct).ConfigureAwait(false)).Credential);

    public async Task<string> CreateAsync(string appId, string actor, string? note = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(appId) || appId.Length > 128 ||
            appId.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("Invalid application identifier.", nameof(appId));
        var key = ApiCredential.GenerateKey();
        var initial = new ApiCredential(appId, ApiCredential.Digest(key), [], Note: note);
        await CommitAsync(appId, null, initial, actor, "caller.created", ct).ConfigureAwait(false);
        return key;
    }

    public async Task<string> RotateAsync(string appId, string actor, CancellationToken ct = default)
    {
        var current = await FindAsync(appId, ct).ConfigureAwait(false);
        var key = ApiCredential.GenerateKey();
        var next = current.Credential with { KeyHash = ApiCredential.Digest(key) };
        await CommitAsync(next.AppId, current.Revision, next, actor, "caller.rotated", ct).ConfigureAwait(false);
        return key;
    }

    public async Task UpdateAsync(string appId, string actor, bool enabled, IEnumerable<string> scopes,
        DateTimeOffset? expiresAt, string? note, CancellationToken ct = default)
    {
        var current = await FindAsync(appId, ct).ConfigureAwait(false);
        var next = current.Credential with
        {
            Enabled = enabled, Scopes = catalog.Validate(scopes), ExpiresAt = expiresAt, Note = note
        };
        await CommitAsync(next.AppId, current.Revision, next, actor, "caller.updated", ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string appId, string actor, CancellationToken ct = default)
    {
        var current = await FindAsync(appId, ct).ConfigureAwait(false);
        await CommitAsync(current.Credential.AppId, current.Revision, null, actor, "caller.deleted", ct).ConfigureAwait(false);
    }

    private async ValueTask<CallerVersion> FindAsync(string appId, CancellationToken ct) =>
        await store.FindAsync(appId, ct).ConfigureAwait(false) ?? throw new KeyNotFoundException("Unknown caller.");

    private async ValueTask CommitAsync(string id, string? revision, ApiCredential? next,
        string actor, string action, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var change = new CallerChange(id, revision, next, actor, action, clock.GetUtcNow());
        if (!await store.TryCommitAsync(change, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Caller changed concurrently. Reload the caller.");
    }
}
