using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ServiceMantle.ApiKey.Http;
using Xunit;

namespace ServiceMantle.ApiKey.Tests;

public sealed class AuthenticationTests
{
    private static readonly ScopeCatalog Catalog = new(["read", "write"]);

    [Fact]
    public async Task Named_policy_requires_one_live_key_and_the_exact_scope()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var store = new MemoryRegistry();
        builder.Services.AddSingleton<ICallerSource>(store);
        builder.Services.AddSingleton<IClaimsTransformation, AdditionalIdentity>();
        builder.Services.AddServiceMantleApiKey(Catalog, "X-Old-Key");
        await using var app = builder.Build();
        app.MapGet("/", () => "ok").RequireAuthorization(ApiKeyHandler.SchemeName + ":read");
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();
        var manager = new CallerManager(store, Catalog, TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;
        var key = await manager.CreateAsync("a", "admin", ct: ct);

        async Task Check(HttpStatusCode status, string? value, bool legacy = false, bool both = false)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/");
            if (value is not null) req.Headers.Add(legacy ? "X-Old-Key" : ApiKeyHandler.Header, value);
            if (both) req.Headers.Add("X-Old-Key", key);
            using var response = await client.SendAsync(req, ct);
            Assert.Equal(status, response.StatusCode);
        }

        var summary = await manager.GetAsync("a", ct);
        Assert.Equal("a", summary.AppId);
        Assert.Empty(summary.Scopes);
        Assert.DoesNotContain(ApiCredential.Digest(key), System.Text.Json.JsonSerializer.Serialize(await manager.ListAsync(ct)));
        await Check(HttpStatusCode.Unauthorized, null);
        await Check(HttpStatusCode.Forbidden, key);
        await manager.UpdateAsync("a", "admin", true, ["read"], null, null, ct);
        await Check(HttpStatusCode.OK, key);
        await Check(HttpStatusCode.OK, key, legacy: true);
        await Check(HttpStatusCode.Unauthorized, key, both: true);
        await Check(HttpStatusCode.Unauthorized, key + "," + key);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            manager.UpdateAsync("a", "admin", true, ["READ"], null, null, ct));
        await manager.UpdateAsync("a", "admin", false, ["read"], null, null, ct);
        var next = await manager.RotateAsync("a", "admin", ct);
        await Check(HttpStatusCode.Unauthorized, next);
        await manager.UpdateAsync("a", "admin", true, ["read"], DateTimeOffset.UnixEpoch, null, ct);
        await Check(HttpStatusCode.Unauthorized, next);
        await manager.UpdateAsync("a", "admin", true, ["read"], null, null, ct);
        await Check(HttpStatusCode.Unauthorized, key);
        await Check(HttpStatusCode.OK, next);
        store.Down = true;
        await Check(HttpStatusCode.ServiceUnavailable, next);
        store.Down = false;
        await manager.DeleteAsync("a", "admin", ct);
        await Check(HttpStatusCode.Unauthorized, next);
        Assert.Equal("caller.deleted", store.Changes.Last().Action);
        Assert.DoesNotContain(key, string.Join(",", store.Changes));
    }

    [Fact]
    public async Task Managed_registration_shares_a_store_and_preserves_concurrent_changes()
    {
        var services = new ServiceCollection();
        services.AddServiceMantleManagedApiKeys<MemoryRegistry>(Catalog);
        await using var host = services.BuildServiceProvider();
        await using var scope = host.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<CallerManager>();
        var store = scope.ServiceProvider.GetRequiredService<MemoryRegistry>();
        var ct = TestContext.Current.CancellationToken;
        var key = await manager.CreateAsync("example", "admin", ct: ct);
        Assert.Same(store, scope.ServiceProvider.GetRequiredService<ICallerSource>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.CreateAsync("example", "other", ct: ct));
        Assert.Equal("example", ApiCredential.Match(await store.ReadAsync(ct), key, DateTimeOffset.UtcNow)?.AppId);
        Assert.Single(store.Changes);
    }

    [Fact]
    public void Ambiguous_secrets_never_authenticate()
    {
        var one = new ApiCredential("one", ApiCredential.Digest("example"), ["read"]);
        var other = one with { AppId = "two", Enabled = false };
        Assert.Throws<ArgumentException>(() => new ScopeCatalog(["read", "Read"]));
        var duplicate = one with { AppId = "ONE", KeyHash = ApiCredential.Digest("different") };
        Assert.Null(ApiCredential.Match([one, duplicate], "example", DateTimeOffset.UtcNow));
        Assert.Null(ApiCredential.Match([one, other], "example", DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => new StaticCallerSource([one, other], Catalog));
    }

    [Fact]
    public async Task Outbound_key_is_bound_to_one_origin_and_removed_after_sending()
    {
        var uri = new Uri("https://service.example:444");
        Assert.Throws<ArgumentException>(() => new ApiKeyRequestHandler(new Uri("http://example.com"), () => "test"));
        using var client = new HttpClient(new ApiKeyRequestHandler(uri, () => "test") { InnerHandler = new Probe() });
        var ct = TestContext.Current.CancellationToken;
        using var result = await client.GetAsync(uri, ct);
        using var content = new StringContent("body");
        content.Headers.Add(ApiKeyHandler.Header, "other");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PostAsync(uri, content, ct));
        Assert.False(result.RequestMessage!.Headers.Contains(ApiKeyHandler.Header));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync("https://service.example", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync("https://other.example:444", ct));
    }

    private sealed class AdditionalIdentity : IClaimsTransformation
    {
        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            var user = new ClaimsIdentity("Cookie");
            user.AddClaim(new Claim(ApiKeyHandler.ScopeClaim, "read"));
            user.AddClaim(new Claim(ClaimTypes.Name, "other"));
            var combined = new ClaimsPrincipal(new[] { user }.Concat(principal.Identities));
            Assert.Equal("a", ApiKeyHandler.GetAppId(combined));
            return Task.FromResult(combined);
        }
    }

    private sealed class Probe : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("test", Assert.Single(request.Headers.GetValues(ApiKeyHandler.Header)));
            return Task.FromResult(new HttpResponseMessage { RequestMessage = request });
        }
    }

    private sealed class MemoryRegistry : ICallerStore
    {
        private CallerVersion? _entry;
        public bool Down { get; set; }
        public List<CallerChange> Changes { get; } = [];

        public ValueTask<CallerVersion?> FindAsync(string appId, CancellationToken ct) => ValueTask.FromResult(_entry);

        public ValueTask<IReadOnlyList<ApiCredential>> ReadAsync(CancellationToken ct)
        {
            if (Down) throw new IOException();
            return ValueTask.FromResult<IReadOnlyList<ApiCredential>>(_entry == null ? [] : [_entry.Credential]);
        }

        public ValueTask<bool> TryCommitAsync(CallerChange change, CancellationToken ct)
        {
            if (change.ExpectedRevision != _entry?.Revision) return ValueTask.FromResult(false);
            Changes.Add(change);
            _entry = change.Replacement == null ? null : new CallerVersion(change.Replacement, Guid.NewGuid().ToString());
            return ValueTask.FromResult(true);
        }
    }
}
