using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ServiceMantle.ApiKey;
using ServiceMantle.ApiKey.Http;

namespace Microsoft.Extensions.DependencyInjection;

public static class ServiceMantleApiKeyExtensions
{
    /// <summary>Register the named scheme with a host-provided ICallerSource.</summary>
    public static IServiceCollection AddServiceMantleApiKey(this IServiceCollection services,
        ScopeCatalog catalog, string? legacyHeader = null)
    {
        services.AddSingleton(catalog);
        services.AddAuthentication().AddScheme<ApiKeyOptions, ApiKeyHandler>(
            ApiKeyHandler.SchemeName, o => o.LegacyHeader = legacyHeader);
        services.AddAuthorization(options =>
        {
            foreach (var scope in catalog.Names)
                options.AddPolicy(ApiKeyHandler.SchemeName + ":" + scope, policy => policy
                    .AddAuthenticationSchemes(ApiKeyHandler.SchemeName)
                    .RequireAuthenticatedUser().RequireAssertion(c => ApiKeyHandler.HasScope(c.User, scope)));
        });
        return services;
    }

    /// <summary>Opt in to commands on a host-owned writable registry. No anonymous management endpoints.</summary>
    public static IServiceCollection AddServiceMantleManagedApiKeys<TStore>(this IServiceCollection services,
        ScopeCatalog catalog, string? legacyHeader = null) where TStore : class, ICallerStore
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<TStore>();
        services.AddScoped<ICallerStore>(sp => sp.GetRequiredService<TStore>());
        services.AddScoped<ICallerSource>(sp => sp.GetRequiredService<TStore>());
        services.AddScoped<CallerManager>();
        return services.AddServiceMantleApiKey(catalog, legacyHeader);
    }

    /// <summary>Bind a static array containing AppId, KeyHash, Scopes, Enabled and ExpiresAt.</summary>
    public static IServiceCollection AddServiceMantleStaticApiKeys(this IServiceCollection services,
        ScopeCatalog catalog, IConfiguration section)
    {
        var callers = section.GetChildren().Select(c => new ApiCredential(
            c["AppId"] ?? "", c["KeyHash"] ?? "", c.GetSection("Scopes").Get<string[]>() ?? [],
            c.GetValue("Enabled", true), c.GetValue<DateTimeOffset?>("ExpiresAt")));
        services.AddSingleton<ICallerSource>(new StaticCallerSource(callers, catalog));
        return services.AddServiceMantleApiKey(catalog);
    }

    /// <summary>Use a dedicated client. Redirects and cookies are disabled on the primary handler.</summary>
    public static IHttpClientBuilder AddServiceMantleApiKeyClient(this IServiceCollection services,
        string name, Uri origin, Func<string> getKey, bool allowIsolatedHttp = false) =>
        services.AddHttpClient(name, client => client.BaseAddress = origin)
            .RedactLoggedHeaders(_ => true)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .AddHttpMessageHandler(() => new ApiKeyRequestHandler(origin, getKey, allowIsolatedHttp));
}
