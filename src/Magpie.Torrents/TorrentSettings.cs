using System;
using System.ComponentModel.DataAnnotations;

namespace Magpie.Torrents;

internal static class TorrentSettings
{
    internal static Uri ParseHost(string? host)
    {
        if (!Uri.TryCreate(host, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0)
        {
            throw Invalid("host", "Enter an absolute HTTP or HTTPS URL without credentials.");
        }

        return uri;
    }

    internal static ValidationException Invalid(string key, string message)
    {
        return new ValidationException(new ValidationResult(message, [key]), null, null);
    }

    internal static bool IsPaused(string? value)
    {
        return value == "1" || (bool.TryParse(value, out var paused) && paused);
    }
}
