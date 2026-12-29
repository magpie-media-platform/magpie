using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Integrations;
using Magpie.Torrents;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Deluge;

internal sealed class DelugeClient(
    HttpClient httpClient,
    TimeProvider timeProvider,
    ILogger<DelugeClient> logger) : ITorrentClient<DelugeSettings>
{
    private static readonly string[] Fields =
    [
        "state",
        "message",
        "progress",
        "download_location",
        "files",
        "ratio",
        "stop_ratio",
        "stop_at_ratio"
    ];

    public async Task<string> GetVersionAsync(DelugeSettings settings, CancellationToken cancellationToken)
    {
        var session = await ConnectAsync(settings, cancellationToken).ConfigureAwait(false);
        var result = await session.SendAsync("daemon.get_version", [], cancellationToken).ConfigureAwait(false);
        var version = result.GetString();
        return !string.IsNullOrWhiteSpace(version) ? version : throw new JsonException();
    }

    public async Task<string> AddTorrentAsync(
        DelugeSettings settings,
        TorrentPayload payload,
        CancellationToken cancellationToken)
    {
        var session = await ConnectAsync(settings, cancellationToken).ConfigureAwait(false);

        // libtorrent 2 uses the first 20 bytes of the v2 hash. Older daemons use the v1 hash.
        var hashes = payload.InfoHashes;
        var fileId = hashes.V1OrV2.Truncate().ToHex().ToLowerInvariant();
        string[] ids = hashes is { V1: not null, V2: { } v2 }
            ? [v2.Truncate().ToHex().ToLowerInvariant(), fileId]
            : [fileId];
        var existing = await FindTorrentAsync(session, ids, cancellationToken).ConfigureAwait(false);
        if (existing is { } torrent)
        {
            return torrent.Id;
        }

        var options = new Dictionary<string, object> { ["add_paused"] = settings.AddPaused };
        if (!string.IsNullOrEmpty(settings.DownloadDirectory))
        {
            options["download_location"] = settings.DownloadDirectory;
        }

        var name = $"{fileId}.torrent";
        var result = await session.SendAsync(
            payload.IsMagnet ? "core.add_torrent_magnet" : "core.add_torrent_file",
            payload.IsMagnet ? [payload.Value, options] : [name, payload.Value, options],
            cancellationToken).ConfigureAwait(false);

        var hash = result.GetString();
        if (string.IsNullOrWhiteSpace(hash))
        {
            throw new InvalidOperationException("Deluge did not confirm the torrent.");
        }

        try
        {
            var labels = await session.SendAsync("label.get_labels", [], cancellationToken).ConfigureAwait(false);
            if (!labels.EnumerateArray().Any(item => item.GetString() == settings.Label))
            {
                await session.SendAsync("label.add", [settings.Label], cancellationToken).ConfigureAwait(false);
            }

            await session.SendAsync("label.set_torrent", [hash, settings.Label], cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The daemon accepted the download before the optional Label plugin ran.
            logger.LogDebug(ex, "Deluge could not apply the label to torrent {Hash}.", hash);
        }

        return hash;
    }

    public async Task<IReadOnlyDictionary<string, DownloadInfo>> GetDownloadsAsync(
        DelugeSettings settings,
        IReadOnlyCollection<string> hashes,
        CancellationToken cancellationToken)
    {
        var session = await ConnectAsync(settings, cancellationToken).ConfigureAwait(false);
        var torrents = await session.SendAsync(
            "core.get_torrents_status",
            [new { id = hashes.Select(hash => hash.ToLowerInvariant()) }, Fields],
            cancellationToken).ConfigureAwait(false);

        // A paused session also reports every torrent as paused.
        var sessionPaused = torrents.EnumerateObject()
            .Any(pair => pair.Value.GetProperty("state").GetString() == "Paused") &&
            (await session.SendAsync("core.is_session_paused", [], cancellationToken).ConfigureAwait(false))
                .GetBoolean();

        var downloads = new Dictionary<string, DownloadInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in torrents.EnumerateObject())
        {
            var torrent = pair.Value;

            // When Deluge moves a preallocated file, its size can exceed the downloaded bytes.
            var progress = Math.Clamp(torrent.GetProperty("progress").GetDecimal(), 0m, 100m);
            var mapping = torrent.GetProperty("state").GetString().ToMappingResult(
                torrent.GetProperty("message").GetString(),
                progress,
                torrent.GetProperty("ratio").GetDouble(),
                torrent.GetProperty("stop_ratio").GetDouble(),
                torrent.GetProperty("stop_at_ratio").GetBoolean(),
                sessionPaused);

            downloads[pair.Name] = new DownloadInfo
            {
                ExternalId = pair.Name,
                Status = mapping.Status,
                StatusReason = mapping.StatusReason,
                OutputPath = TorrentPath.Resolve(
                    torrent.GetProperty("download_location").GetString(),
                    torrent.GetProperty("files").EnumerateArray().Select(file => file.GetProperty("path").GetString())),
                ProgressPercent = progress,
                HeldByPolicy = mapping.HeldByPolicy
            };
        }

        return downloads;
    }

    public async Task<bool> RemoveTorrentAsync(
        DelugeSettings settings,
        string hash,
        bool deleteFiles,
        CancellationToken cancellationToken)
    {
        var session = await ConnectAsync(settings, cancellationToken).ConfigureAwait(false);
        var id = hash.ToLowerInvariant();
        if (await FindTorrentAsync(session, [id], cancellationToken).ConfigureAwait(false) is null)
        {
            return false;
        }

        var result = await session.SendAsync("core.remove_torrent", [id, deleteFiles], cancellationToken)
            .ConfigureAwait(false);
        if (!result.GetBoolean())
        {
            throw new InvalidOperationException("Deluge did not confirm removal.");
        }

        return true;
    }

    public async Task<bool> SetPausedAsync(
        DelugeSettings settings,
        string hash,
        bool paused,
        CancellationToken cancellationToken)
    {
        var session = await ConnectAsync(settings, cancellationToken).ConfigureAwait(false);
        var id = hash.ToLowerInvariant();
        await session.SendAsync(
            paused ? "core.pause_torrent" : "core.resume_torrent",
            [id],
            cancellationToken).ConfigureAwait(false);
        return await TorrentTransition.ConfirmAsync(
            async () =>
            {
                var torrent = await FindTorrentAsync(session, [id], cancellationToken).ConfigureAwait(false);
                var state = torrent?.State;
                return paused ? state == "Paused" : state is "Downloading" or "Seeding" or "Checking" or "Allocating";
            },
            timeProvider,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(string Id, string State)?> FindTorrentAsync(
        DelugeSession session,
        string[] ids,
        CancellationToken cancellationToken)
    {
        var result = await session.SendAsync(
            "core.get_torrents_status",
            [new { id = ids }, new[] { "state" }],
            cancellationToken).ConfigureAwait(false);
        foreach (var id in ids)
        {
            if (result.TryGetProperty(id, out var torrent))
            {
                return (id, torrent.GetProperty("state").GetString() ?? throw new JsonException());
            }
        }

        return null;
    }

    private async Task<DelugeSession> ConnectAsync(DelugeSettings settings, CancellationToken cancellationToken)
    {
        var session = new DelugeSession(httpClient, settings.Host, settings.Password);
        await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }
}
