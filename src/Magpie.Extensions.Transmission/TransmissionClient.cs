using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models;
using Magpie.Models.Integrations;
using Magpie.Torrents;

namespace Magpie.Extensions.Transmission;

internal sealed class TransmissionClient(
    HttpClient httpClient,
    TimeProvider timeProvider) : ITorrentClient<TransmissionSettings>
{
    private const string SessionHeader = "X-Transmission-Session-Id";

    private static readonly string[] Fields =
    [
        "hashString",
        "status",
        "error",
        "errorString",
        "percentDone",
        "sizeWhenDone",
        "leftUntilDone",
        "files",
        "downloadDir"
    ];

    public async Task<string> GetVersionAsync(TransmissionSettings settings, CancellationToken cancellationToken)
    {
        var result = await SendAsync(settings, "session-get", new { }, cancellationToken).ConfigureAwait(false);
        var version = result.GetProperty("version").GetString();
        return !string.IsNullOrWhiteSpace(version) ? version : throw new JsonException();
    }

    public async Task<string> AddTorrentAsync(
        TransmissionSettings settings,
        TorrentPayload payload,
        CancellationToken cancellationToken)
    {
        var arguments = new Dictionary<string, object>
        {
            [payload.IsMagnet ? "filename" : "metainfo"] = payload.Value,
            ["paused"] = settings.AddPaused
        };
        if (!string.IsNullOrEmpty(settings.DownloadDirectory))
        {
            arguments["download-dir"] = settings.DownloadDirectory;
        }

        var result = await SendAsync(settings, "torrent-add", arguments, cancellationToken).ConfigureAwait(false);
        if (!result.TryGetProperty("torrent-added", out var torrent) &&
            !result.TryGetProperty("torrent-duplicate", out torrent))
        {
            throw new InvalidOperationException("Transmission did not confirm the torrent.");
        }

        return torrent.GetProperty("hashString").GetString() ?? throw new JsonException();
    }

    public async Task<IReadOnlyDictionary<string, DownloadInfo>> GetDownloadsAsync(
        TransmissionSettings settings,
        IReadOnlyCollection<string> hashes,
        CancellationToken cancellationToken)
    {
        var result = await SendAsync(
            settings,
            "torrent-get",
            new
            {
                ids = hashes,
                fields = Fields
            },
            cancellationToken).ConfigureAwait(false);

        var downloads = new Dictionary<string, DownloadInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var torrent in result.GetProperty("torrents").EnumerateArray())
        {
            var hash = torrent.GetProperty("hashString").GetString() ?? throw new JsonException();
            var progress = torrent.GetProperty("percentDone").GetDecimal();

            var complete = torrent.GetProperty("sizeWhenDone").GetInt64() > 0 &&
                torrent.GetProperty("leftUntilDone").GetInt64() == 0;
            var mapping = torrent.GetProperty("status").GetInt32().ToMappingResult(
                torrent.GetProperty("error").GetInt32(),
                torrent.GetProperty("errorString").GetString(),
                complete);
            downloads[hash] = new DownloadInfo
            {
                ExternalId = hash,
                Status = mapping.Status,
                StatusReason = mapping.StatusReason,
                ProgressPercent = progress * 100m,
                OutputPath = TorrentPath.Resolve(
                    torrent.GetProperty("downloadDir").GetString(),
                    torrent.GetProperty("files").EnumerateArray().Select(file => file.GetProperty("name").GetString())),
                HeldByPolicy = mapping.HeldByPolicy
            };
        }

        return downloads;
    }

    public async Task<bool> RemoveTorrentAsync(
        TransmissionSettings settings,
        string hash,
        bool deleteFiles,
        CancellationToken cancellationToken)
    {
        if (await GetStatusAsync(settings, hash, cancellationToken).ConfigureAwait(false) is null)
        {
            return false;
        }

        var arguments = new Dictionary<string, object>
        {
            ["ids"] = new[] { hash },
            ["delete-local-data"] = deleteFiles
        };
        await SendAsync(settings, "torrent-remove", arguments, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetPausedAsync(
        TransmissionSettings settings,
        string hash,
        bool paused,
        CancellationToken cancellationToken)
    {
        await SendAsync(
            settings,
            paused ? "torrent-stop" : "torrent-start",
            new { ids = new[] { hash } },
            cancellationToken).ConfigureAwait(false);
        return await TorrentTransition.ConfirmAsync(
            async () =>
            {
                var torrent = await GetStatusAsync(settings, hash, cancellationToken).ConfigureAwait(false);
                return torrent is { } current && current.Status.ConfirmsTransition(current.Error, paused);
            },
            timeProvider,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<(int Status, int Error)?> GetStatusAsync(
        TransmissionSettings settings,
        string hash,
        CancellationToken cancellationToken)
    {
        var result = await SendAsync(
            settings,
            "torrent-get",
            new
            {
                ids = new[] { hash },
                fields = new[] { "hashString", "status", "error" }
            },
            cancellationToken).ConfigureAwait(false);
        var torrents = result.GetProperty("torrents");
        foreach (var torrent in torrents.EnumerateArray())
        {
            if (string.Equals(torrent.GetProperty("hashString").GetString(), hash, StringComparison.OrdinalIgnoreCase))
            {
                return (torrent.GetProperty("status").GetInt32(), torrent.GetProperty("error").GetInt32());
            }
        }

        return torrents.GetArrayLength() == 0
            ? null
            : throw new JsonException("Transmission returned a different torrent.");
    }

    private async Task<JsonElement> SendAsync(
        TransmissionSettings settings,
        string method,
        object arguments,
        CancellationToken cancellationToken)
    {
        string? sessionId = null;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Host)
            {
                Content = JsonContent.Create(new
                {
                    method,
                    arguments
                })
            };
            if (!string.IsNullOrEmpty(settings.Username))
            {
                var credentials = Encoding.UTF8.GetBytes($"{settings.Username}:{settings.Password}");
                request.Headers.Authorization = new AuthenticationHeaderValue(
                    "Basic",
                    Convert.ToBase64String(credentials));
            }

            if (sessionId is not null)
            {
                request.Headers.Add(SessionHeader, sessionId);
            }

            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Conflict &&
                sessionId is null &&
                response.Headers.TryGetValues(SessionHeader, out var headers))
            {
                sessionId = headers.Single();
                continue;
            }

            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken)
                .ConfigureAwait(false);
            var outcome = result.GetProperty("result").GetString();
            if (outcome != "success")
            {
                var message = $"Transmission rejected the request: {outcome}.";
                throw method == "torrent-add"
                    ? new ReleasePayloadRejectedException(
                        message,
                        outcome is not ("invalid or corrupt torrent file" or "unrecognized info"))
                    : new InvalidOperationException(message);
            }

            var output = result.GetProperty("arguments");
            return output.ValueKind == JsonValueKind.Object ? output : throw new JsonException();
        }
    }
}
