using System;
using System.Collections.Generic;
using System.Globalization;

namespace Magpie.Extensions.Sabnzbd;

internal sealed record SabnzbdSettings
{
    public const string HostKey = "host";
    public const string ApiKeyKey = "apiKey";
    public const string CategoryKey = "category";
    public const string PausedKey = "paused";
    public const string PriorityKey = "priority";
    public const string DefaultCategory = "magpie";

    private SabnzbdSettings(Uri host, string apiKey, string category, bool addPaused, int priority)
    {
        Host = host;
        ApiKey = apiKey;
        Category = category;
        AddPaused = addPaused;
        Priority = priority;
    }

    public Uri Host { get; }

    public string ApiKey { get; }

    public string Category { get; }

    public bool AddPaused { get; }

    public int Priority { get; }

    public static SabnzbdSettings Parse(IReadOnlyDictionary<string, string> settings)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        if (!TryGet(settings, HostKey, out var rawHost) || string.IsNullOrWhiteSpace(rawHost))
        {
            throw new ArgumentException(
                $"SABnzbd setting {HostKey} is required.");
        }

        if (!Uri.TryCreate(rawHost, UriKind.Absolute, out var hostUri) ||
            hostUri.Scheme is not ("http" or "https") ||
            hostUri.UserInfo.Length > 0 || hostUri.Query.Length > 0 || hostUri.Fragment.Length > 0)
        {
            throw new ArgumentException(
                $"SABnzbd setting {HostKey} must be an HTTP or HTTPS URL without credentials, query, or fragment.");
        }

        if (!hostUri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal))
        {
            hostUri = new Uri(hostUri.AbsoluteUri + "/", UriKind.Absolute);
        }

        if (!TryGet(settings, ApiKeyKey, out var apiKey) || string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException(
                $"SABnzbd setting {ApiKeyKey} is required.");
        }

        var category = TryGet(settings, CategoryKey, out var c) && !string.IsNullOrWhiteSpace(c)
            ? c.Trim()
            : DefaultCategory;

        var addPaused = TryGet(settings, PausedKey, out var paused) && ParseBool(paused);

        var priority = 0;
        if (TryGet(settings, PriorityKey, out var prio) && !string.IsNullOrWhiteSpace(prio) &&
            (!int.TryParse(prio, NumberStyles.Integer, CultureInfo.InvariantCulture, out priority) ||
                priority is < -2 or > 2))
        {
            throw new ArgumentException($"SABnzbd setting {PriorityKey} must be from -2 to 2.");
        }

        return new SabnzbdSettings(hostUri, apiKey.Trim(), category, addPaused, priority);
    }

    private static bool ParseBool(string value)
    {
        if (bool.TryParse(value, out var b))
        {
            return b;
        }

        return value == "1";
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
