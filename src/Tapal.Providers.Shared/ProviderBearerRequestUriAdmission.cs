namespace Tapal.Providers.Shared;

/// <summary>
/// Rejects a bearer request that resolves outside its caller-configured API root
/// before the Authorization header is attached. This does not control an injected
/// transport's redirects, cookies, handler rewrites, or actual network peer.
/// </summary>
internal static class ProviderBearerRequestUriAdmission
{
    public static Uri Resolve(Uri configuredBase, string path)
    {
        ArgumentNullException.ThrowIfNull(configuredBase);
        if (!configuredBase.IsAbsoluteUri ||
            (configuredBase.Scheme != Uri.UriSchemeHttps &&
             configuredBase.Scheme != Uri.UriSchemeHttp) ||
            configuredBase.UserInfo.Length != 0 ||
            configuredBase.Query.Length != 0 ||
            configuredBase.Fragment.Length != 0 ||
            !configuredBase.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
            throw new InvalidOperationException("Configured provider API root is not an absolute HTTP(S) directory URI.");

        if (!Uri.TryCreate(configuredBase, path, out var resolved) ||
            !string.Equals(resolved.Scheme, configuredBase.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(resolved.IdnHost, configuredBase.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            resolved.Port != configuredBase.Port ||
            resolved.UserInfo.Length != 0 ||
            resolved.Fragment.Length != 0 ||
            !resolved.AbsolutePath.StartsWith(configuredBase.AbsolutePath, StringComparison.Ordinal))
            throw new InvalidOperationException("Provider request left the configured API root before send.");

        return resolved;
    }
}
