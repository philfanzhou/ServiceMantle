namespace ServiceMantle.ApiKey.Http;

/// <summary>Attach credentials only to requests for the explicitly configured origin.</summary>
public sealed class ApiKeyRequestHandler : DelegatingHandler
{
    private readonly Uri _origin;
    private readonly Func<string> _getKey;

    public ApiKeyRequestHandler(Uri origin, Func<string> getKey, bool allowIsolatedHttp = false)
    {
        if (!origin.IsAbsoluteUri || origin.UserInfo.Length != 0 ||
            (origin.Scheme != Uri.UriSchemeHttps && !(allowIsolatedHttp && origin.Scheme == Uri.UriSchemeHttp)))
            throw new ArgumentException("A trusted HTTPS origin is required.", nameof(origin));
        _origin = origin;
        _getKey = getKey;
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Use the asynchronous API key client.");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri ||
            uri.Scheme != _origin.Scheme || uri.IdnHost != _origin.IdnHost || uri.Port != _origin.Port ||
            uri.UserInfo.Length != 0 || request.Headers.Host != null || request.Headers.Contains(ApiKeyHandler.Header) ||
            request.Content?.Headers.Contains(ApiKeyHandler.Header) == true)
            throw new InvalidOperationException("Unexpected API key destination or header.");
        var key = _getKey();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 1024 || key.Contains(',') || key.Any(char.IsControl))
            throw new InvalidOperationException("Invalid outbound API key.");
        request.Headers.Add(ApiKeyHandler.Header, key);
        try { return await base.SendAsync(request, cancellationToken).ConfigureAwait(false); }
        finally { request.Headers.Remove(ApiKeyHandler.Header); }
    }
}
