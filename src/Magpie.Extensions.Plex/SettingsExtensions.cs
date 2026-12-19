using System;
using System.Collections.Generic;

namespace Magpie.Extensions.Plex;

internal static class SettingsExtensions
{
    public const string InvalidHostMessage =
        "Use an absolute HTTP or HTTPS URL without credentials, a query or a fragment.";

    public static Uri? ParseHost(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var host) ||
            host.Scheme is not ("http" or "https") ||
            host.UserInfo.Length != 0 || host.Query.Length != 0 || host.Fragment.Length != 0)
        {
            return null;
        }

        return host.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
            ? host
            : new Uri(host.AbsoluteUri + "/", UriKind.Absolute);
    }

    public static PlexSettings ToPlexSettings(this IReadOnlyDictionary<string, string> settings)
    {
        if (!settings.TryGetValueIgnoringCase(PlexSettings.HostKey, out var rawHost) ||
            string.IsNullOrWhiteSpace(rawHost))
        {
            throw new ArgumentException($"Plex setting {PlexSettings.HostKey} is required.");
        }

        var hostUri = ParseHost(rawHost) ?? throw new ArgumentException(InvalidHostMessage);

        if (!settings.TryGetValueIgnoringCase(PlexSettings.TokenKey, out var token) ||
            string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException($"Plex setting {PlexSettings.TokenKey} is required.");
        }

        return new PlexSettings(hostUri, token);
    }

    public static bool TryGetValueIgnoringCase(
        this IReadOnlyDictionary<string, string> settings,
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
