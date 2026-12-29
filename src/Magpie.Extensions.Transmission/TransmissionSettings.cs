using System;
using System.Collections.Generic;

using Magpie.Torrents;

namespace Magpie.Extensions.Transmission;

internal sealed record TransmissionSettings
{
    public const string HostKey = "host";

    public const string UsernameKey = "username";

    public const string PasswordKey = "password";

    public const string DownloadDirectoryKey = "downloadDirectory";

    public const string PausedKey = "paused";

    private TransmissionSettings(
        Uri host,
        string? username,
        string? password,
        string? downloadDirectory,
        bool addPaused)
    {
        Host = host;
        Username = username;
        Password = password;
        DownloadDirectory = downloadDirectory;
        AddPaused = addPaused;
    }

    public Uri Host { get; }

    public string? Username { get; }

    public string? Password { get; }

    public string? DownloadDirectory { get; }

    public bool AddPaused { get; }

    public static TransmissionSettings Parse(IReadOnlyDictionary<string, string> settings)
    {
        var values = new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase);
        var host = TorrentSettings.ParseHost(values.GetValueOrDefault(HostKey));
        var directory = values.GetValueOrDefault(DownloadDirectoryKey)?.Trim();
        var paused = TorrentSettings.IsPaused(values.GetValueOrDefault(PausedKey));
        var username = values.GetValueOrDefault(UsernameKey);
        var password = values.GetValueOrDefault(PasswordKey);
        if (string.IsNullOrEmpty(username) != string.IsNullOrEmpty(password))
        {
            throw TorrentSettings.Invalid(
                string.IsNullOrEmpty(username) ? UsernameKey : PasswordKey,
                "Enter both the username and the password or leave both empty.");
        }

        return new TransmissionSettings(NormalizeRpcUri(host), username, password, directory, paused);
    }

    private static Uri NormalizeRpcUri(Uri baseUri)
    {
        var path = baseUri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/transmission/rpc", StringComparison.OrdinalIgnoreCase))
        {
            return new UriBuilder(baseUri) { Path = path }.Uri;
        }

        if (path.EndsWith("/transmission", StringComparison.OrdinalIgnoreCase))
        {
            var uriBuilder = new UriBuilder(baseUri)
            {
                Path = $"{path}/rpc"
            };
            return uriBuilder.Uri;
        }

        var normalizedPath = string.IsNullOrEmpty(path) ? "/transmission/rpc" : $"{path}/transmission/rpc";
        var builder = new UriBuilder(baseUri)
        {
            Path = normalizedPath
        };
        return builder.Uri;
    }
}
