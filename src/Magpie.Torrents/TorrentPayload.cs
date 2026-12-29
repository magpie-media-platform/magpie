using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Models.Integrations;
using Magpie.Sdk.Services;

using MonoTorrent;

namespace Magpie.Torrents;

internal sealed record TorrentPayload(string Value, bool IsMagnet, InfoHashes InfoHashes)
{
    internal static async Task<TorrentPayload> FetchAsync(
        Release release,
        ReleaseGrabContext context,
        IIndexerService indexerService,
        IHttpClientFactory httpClientFactory,
        string clientName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (release.InfoUrl is not { IsAbsoluteUri: true } url)
        {
            throw new ReleasePayloadRejectedException("The release has no valid download URL.");
        }

        if (url.Scheme == "magnet")
        {
            return FromMagnet(url);
        }

        if (url.Scheme is not ("http" or "https"))
        {
            throw new ReleasePayloadRejectedException("The release has an unsupported download URL.");
        }

        byte[] bytes;
        string? type;
        try
        {
            var payload = context.IndexerConnectionId is { } connectionId
                ? await indexerService.FetchPayloadAsync(connectionId, url, cancellationToken).ConfigureAwait(false)
                : null;
            using var client = payload is null ? httpClientFactory.CreateClient(clientName) : null;
            using var response = payload ?? await client!.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.Headers.Location is { IsAbsoluteUri: true, Scheme: "magnet" } location)
            {
                return FromMagnet(location);
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                throw new ReleasePayloadRejectedException(
                    $"The indexer returned HTTP {status} instead of a .torrent file.",
                    status is 401 or 403 or 408 or 429 or >= 500);
            }

            bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            type = response.Content.Headers.ContentType?.MediaType;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
            or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ReleasePayloadRejectedException(
                "Magpie could not get the .torrent file from the indexer.",
                transient: true);
        }

        if (!Torrent.TryLoad(bytes, out var torrent))
        {
            var start = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 512))
                .TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            var reason = bytes.Length switch
            {
                0 => "an empty response",
                _ when start.StartsWith('<') || type?.Contains("html", StringComparison.OrdinalIgnoreCase) == true
                    => "an HTML page",
                _ when start.StartsWith('d') => "a damaged or incomplete file",
                _ when start.All(c => !char.IsControl(c) || char.IsWhiteSpace(c)) => "text",
                _ => "an invalid file"
            };
            throw new ReleasePayloadRejectedException($"The indexer returned {reason} instead of a .torrent file.");
        }

        return new TorrentPayload(Convert.ToBase64String(bytes), false, torrent.InfoHashes);
    }

    private static TorrentPayload FromMagnet(Uri url)
    {
        if (!MagnetLink.TryParse(url.AbsoluteUri, out var magnet))
        {
            throw new ReleasePayloadRejectedException("The release has an invalid magnet link.");
        }

        return new TorrentPayload(url.AbsoluteUri, true, magnet.InfoHashes);
    }
}
