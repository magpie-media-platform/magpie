using System;

namespace Magpie.Extensions.Plex;

internal sealed record PlexSettings
{
    public const string HostKey = "host";

    public const string TokenKey = "token";

    internal PlexSettings(Uri host, string token)
    {
        Host = host;
        Token = token;
    }

    public Uri Host { get; }

    public string Token { get; }
}
