using System;
using System.Collections.Generic;

namespace Magpie.Extensions.Emby;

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

    public static EmbySettings ToEmbySettings(this IReadOnlyDictionary<string, string> settings)
    {
        if (!settings.TryGetValueIgnoringCase(EmbySettings.HostKey, out var rawHost) ||
            string.IsNullOrWhiteSpace(rawHost))
        {
            throw new ArgumentException($"Emby setting {EmbySettings.HostKey} is required.");
        }

        var hostUri = ParseHost(rawHost) ?? throw new ArgumentException(InvalidHostMessage);

        if (!settings.TryGetValueIgnoringCase(EmbySettings.ApiKeyKey, out var apiKey) ||
            string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException($"Emby setting {EmbySettings.ApiKeyKey} is required.");
        }

        return new EmbySettings(hostUri, apiKey);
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
