using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ServiceMantle.ApiKey.Http;

/// <summary>Explicit service scheme. Cookie identities cannot supply missing scopes.</summary>
public sealed class ApiKeyHandler(IOptionsMonitor<ApiKeyOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, ICallerSource source, ScopeCatalog catalog)
    : AuthenticationHandler<ApiKeyOptions>(options, logger, encoder)
{
    public const string SchemeName = "ServiceMantle.ApiKey";
    public const string Header = "X-Api-Key";
    public const string ScopeClaim = "servicemantle:scope";
    private bool _unavailable;

    // Authorization must survive principal merging without trusting claims from other schemes.
    private sealed class KeyIdentity(string appId, string[] scopes) : ClaimsIdentity(SchemeName)
    {
        internal string AppId { get; } = appId;
        internal string[] Scopes { get; } = scopes;
    }

    private static KeyIdentity? Verified(ClaimsPrincipal principal)
    {
        using var identities = principal.Identities.OfType<KeyIdentity>().GetEnumerator();
        if (!identities.MoveNext()) return null;
        var identity = identities.Current;
        return identities.MoveNext() ? null : identity;
    }

    /// <summary>Returns the application verified by this handler, or null for an absent or ambiguous identity.</summary>
    public static string? GetAppId(ClaimsPrincipal principal) => Verified(principal)?.AppId;

    /// <summary>Checks only the verified key's original grants, independently of other claims.</summary>
    public static bool HasScope(ClaimsPrincipal principal, string scope) =>
        Verified(principal)?.Scopes.Contains(scope, StringComparer.Ordinal) == true;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var present = Request.Headers.TryGetValue(Header, out var values);
        if (Options.LegacyHeader is { } legacy && Request.Headers.TryGetValue(legacy, out var old))
        {
            if (present) return AuthenticateResult.Fail("Conflicting credentials.");
            values = old;
        }
        else if (!present) return AuthenticateResult.NoResult();
        if (values.Count != 1 || values[0] is not { Length: > 0 and <= 1024 } key || key.Contains(','))
            return AuthenticateResult.Fail("Invalid API key header.");

        ApiCredential? caller;
        try
        {
            var entries = await source.ReadAsync(Context.RequestAborted).ConfigureAwait(false);
            caller = ApiCredential.Match(entries, key, TimeProvider.GetUtcNow());
        }
        catch (OperationCanceledException) when (Context.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            _unavailable = true;
            Logger.LogError("Caller registry unavailable ({ErrorType})", error.GetType().Name);
            return AuthenticateResult.Fail("Caller registry unavailable.");
        }

        if (caller is null || !caller.Scopes.All(catalog.Names.Contains))
            return AuthenticateResult.Fail("Invalid service credential.");

        var identity = new KeyIdentity(caller.AppId, caller.Scopes.Distinct(StringComparer.Ordinal).ToArray());
        identity.AddClaim(new Claim(ClaimTypes.Name, caller.AppId));
        foreach (var scope in identity.Scopes)
            identity.AddClaim(new Claim(ScopeClaim, scope));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = _unavailable ? 503 : 401;
        return Task.CompletedTask;
    }
}

public sealed class ApiKeyOptions : AuthenticationSchemeOptions
{
    public string? LegacyHeader { get; set; }
}
