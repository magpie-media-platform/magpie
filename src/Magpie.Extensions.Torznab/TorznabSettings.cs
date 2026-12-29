using System;
using System.Collections.Generic;
using System.Linq;

namespace Magpie.Extensions.Torznab;

internal sealed record TorznabSettings
{
    public const string BaseUrlKey = "baseUrl";
    public const string ApiKeyKey = "apiKey";

    private static readonly string[] KeyParameters = ["apikey", "jackett_apikey"];

    public required Uri EndpointUri { get; init; }

    public required string ApiKey { get; init; }

    public static string? FindProblem(IReadOnlyDictionary<string, string> settings)
    {
        var url = settings.GetValueOrDefault(BaseUrlKey)?.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            return "Enter the Torznab feed URL as an HTTP or HTTPS address without credentials or a query.";
        }

        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        return path.Contains("/indexers/all/", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/indexers/", StringComparison.OrdinalIgnoreCase) && path.Contains(':')
            ? "This feed combines several trackers. Add the feed of each tracker instead."
            : null;
    }

    public static TorznabSettings Parse(IReadOnlyDictionary<string, string> settings)
    {
        if (FindProblem(settings) is { } problem)
        {
            throw new ArgumentException(problem, nameof(settings));
        }

        return new TorznabSettings
        {
            EndpointUri = new Uri(settings[BaseUrlKey].Trim()),
            ApiKey = settings.GetValueOrDefault(ApiKeyKey)?.Trim() ?? string.Empty
        };
    }

    public static bool NeedsKey(Uri uri)
    {
        return uri.Query.TrimStart('?').Split('&')
            .Any(part => KeyParameters.Contains(part.Split('=', 2)[0], StringComparer.OrdinalIgnoreCase));
    }

    public static Uri RemoveKey(Uri uri)
    {
        return ReplaceKey(uri, string.Empty);
    }

    public Uri AddKey(Uri uri)
    {
        return ReplaceKey(uri, ApiKey);
    }

    public bool Exposes(Uri uri)
    {
        return ApiKey.Length > 0 && !Serves(uri) &&
            Uri.UnescapeDataString(uri.AbsoluteUri).Contains(ApiKey, StringComparison.Ordinal);
    }

    public bool Serves(Uri uri)
    {
        return Uri.Compare(
            EndpointUri,
            uri,
            UriComponents.SchemeAndServer,
            UriFormat.Unescaped,
            StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static Uri ReplaceKey(Uri uri, string key)
    {
        var parts = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(part =>
        {
            var name = part.Split('=', 2)[0];
            return KeyParameters.Contains(name, StringComparer.OrdinalIgnoreCase)
                ? $"{name}={Uri.EscapeDataString(key)}"
                : part;
        });
        return new UriBuilder(uri) { Query = string.Join('&', parts) }.Uri;
    }
}
