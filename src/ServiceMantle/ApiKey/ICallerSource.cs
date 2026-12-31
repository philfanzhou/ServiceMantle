namespace ServiceMantle.ApiKey;

/// <summary>Returns a current snapshot including disabled keys. Never fall back on store failure.</summary>
public interface ICallerSource
{
    ValueTask<IReadOnlyList<ApiCredential>> ReadAsync(CancellationToken cancellationToken);
}
