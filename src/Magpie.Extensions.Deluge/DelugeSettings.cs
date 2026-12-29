using System;
using System.Collections.Generic;
using System.Linq;

using Magpie.Torrents;

namespace Magpie.Extensions.Deluge;

internal sealed record DelugeSettings
{
    public const string HostKey = "host";

    public const string PasswordKey = "password";

    public const string DownloadDirectoryKey = "downloadDirectory";

    public const string LabelKey = "label";

    public const string PausedKey = "paused";

    public const string DefaultLabel = "magpie";

    private DelugeSettings(
        Uri host,
        string password,
        string? downloadDirectory,
        string label,
        bool addPaused)
    {
        Host = host;
        Password = password;
        DownloadDirectory = downloadDirectory;
        Label = label;
        AddPaused = addPaused;
    }

    public Uri Host { get; }

    public string Password { get; }

    public string? DownloadDirectory { get; }

    public string Label { get; }

    public bool AddPaused { get; }

    public static DelugeSettings Parse(IReadOnlyDictionary<string, string> settings)
    {
        var values = new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase);
        var host = TorrentSettings.ParseHost(values.GetValueOrDefault(HostKey));
        var directory = values.GetValueOrDefault(DownloadDirectoryKey)?.Trim();
        var paused = TorrentSettings.IsPaused(values.GetValueOrDefault(PausedKey));
        var password = values.GetValueOrDefault(PasswordKey);
        if (string.IsNullOrEmpty(password))
        {
            throw TorrentSettings.Invalid(PasswordKey, "Enter the Deluge Web UI password.");
        }

        var label = values.GetValueOrDefault(LabelKey)?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(label))
        {
            label = DefaultLabel;
        }

        if (label.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
        {
            throw TorrentSettings.Invalid(
                LabelKey,
                "Use only letters, numbers, hyphens and underscores in the label.");
        }

        return new DelugeSettings(NormalizeJsonUri(host), password, directory, label, paused);
    }

    private static Uri NormalizeJsonUri(Uri baseUri)
    {
        var path = baseUri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/json", StringComparison.OrdinalIgnoreCase))
        {
            return new UriBuilder(baseUri) { Path = path }.Uri;
        }

        var normalizedPath = string.IsNullOrEmpty(path) ? "/json" : $"{path}/json";
        var builder = new UriBuilder(baseUri)
        {
            Path = normalizedPath
        };
        return builder.Uri;
    }
}
