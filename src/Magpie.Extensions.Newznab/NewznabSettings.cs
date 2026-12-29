using System;
using System.Collections.Generic;

namespace Magpie.Extensions.Newznab;

internal sealed record NewznabSettings
{
    public const string BaseUrlKey = "baseUrl";
    public const string ApiKeyKey = "apiKey";
    public const string ApiPathKey = "apiPath";
    public const string DefaultApiPath = "/api";

    public NewznabSettings(Uri baseUrl, string apiPath, string apiKey, Uri endpointUri)
    {
        BaseUrl = baseUrl;
        ApiPath = apiPath;
        ApiKey = apiKey;
        EndpointUri = endpointUri;
    }

    public Uri BaseUrl { get; }

    public string ApiPath { get; }

    public string ApiKey { get; }

    public Uri EndpointUri { get; }

    internal bool Exposes(Uri target)
    {
        return (target.Scheme != BaseUrl.Scheme || !Serves(target)) &&
            Uri.UnescapeDataString(target.AbsoluteUri).Contains(ApiKey, StringComparison.Ordinal);
    }

    internal bool Serves(Uri link)
    {
        try
        {
            var sameSite = string.Equals(BaseUrl.IdnHost, link.IdnHost, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(BaseUrl.IdnHost, "api." + link.IdnHost, StringComparison.OrdinalIgnoreCase);
            var upgradable = BaseUrl is { Scheme: "https", IsDefaultPort: true } &&
                link is { Scheme: "http", IsDefaultPort: true };
            return sameSite && (upgradable || BaseUrl.Scheme == link.Scheme && BaseUrl.Port == link.Port);
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    public static NewznabSettings Parse(
        IReadOnlyDictionary<string, string> settings,
        NewznabPreset? preset = null)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        var rawBaseUrl = TryGet(settings, BaseUrlKey, out var b) && !string.IsNullOrWhiteSpace(b)
            ? b
            : preset?.DefaultBaseUrl;

        if (string.IsNullOrWhiteSpace(rawBaseUrl))
        {
            throw new ArgumentException(
                $"Newznab setting {BaseUrlKey} is required.");
        }

        if (!Uri.TryCreate(rawBaseUrl, UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme is not ("http" or "https") ||
            baseUri.UserInfo.Length > 0 || baseUri.Query.Length > 0 || baseUri.Fragment.Length > 0)
        {
            throw new ArgumentException(
                $"Newznab setting {BaseUrlKey} must be an HTTP or HTTPS URL without credentials, query, or fragment.");
        }

        if (!baseUri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal))
        {
            baseUri = new Uri(baseUri.AbsoluteUri + "/", UriKind.Absolute);
        }

        if (!TryGet(settings, ApiKeyKey, out var apiKey) || string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException(
                $"Newznab setting {ApiKeyKey} is required.");
        }

        var apiPath = TryGet(settings, ApiPathKey, out var p) && !string.IsNullOrWhiteSpace(p)
            ? p.Trim()
            : (preset?.DefaultApiPath ?? DefaultApiPath);

        var trimmedPath = apiPath.TrimStart('/');
        if (apiPath.StartsWith("//", StringComparison.Ordinal) ||
            apiPath.Contains('\\') ||
            !Uri.TryCreate(trimmedPath, UriKind.Relative, out _) ||
            !Uri.TryCreate(baseUri, trimmedPath, out var endpointUri) ||
            !baseUri.IsBaseOf(endpointUri) ||
            endpointUri.Query.Length > 0 || endpointUri.Fragment.Length > 0)
        {
            throw new ArgumentException($"Newznab setting {ApiPathKey} must be a relative path.");
        }

        return new NewznabSettings(baseUri, apiPath, apiKey.Trim(), endpointUri);
    }

    private static bool TryGet(
        IReadOnlyDictionary<string, string> settings,
        string key,
        out string value)
    {
        if (settings.TryGetValue(key, out var direct))
        {
            value = direct ?? string.Empty;
            return direct is not null;
        }

        foreach (var pair in settings)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value ?? string.Empty;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }
}
