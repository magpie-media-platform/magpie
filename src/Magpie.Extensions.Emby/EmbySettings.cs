using System;

namespace Magpie.Extensions.Emby;

internal sealed record EmbySettings
{
    public const string HostKey = "host";

    public const string ApiKeyKey = "apiKey";

    internal EmbySettings(Uri host, string apiKey)
    {
        Host = host;
        ApiKey = apiKey;
    }

    public Uri Host { get; }

    public string ApiKey { get; }
}
