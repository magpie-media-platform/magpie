using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Jellyfin.Models;
using Magpie.Extensions.MediaServers;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Jellyfin;

internal sealed class JellyfinClient(
    HttpClient http,
    ILogger<JellyfinClient> logger) : IJellyfinClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private const string SystemInfoPath = "System/Info";
    private const string LibraryRefreshPath = "Library/Refresh";
    private const string VirtualFoldersPath = "Library/VirtualFolders";
    private const string ItemsPath = "Items";
    private const string MusicBrainzSource = "musicbrainz";

    private static readonly Dictionary<string, string[]> MusicBrainzProviderKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MusicArtist"] = ["MusicBrainzArtist"],
        ["MusicAlbum"] = ["MusicBrainzReleaseGroup"],
        ["Audio"] = ["MusicBrainzRecording", "MusicBrainzTrack"]
    };

    private readonly HttpClient _http = http;
    private readonly ILogger<JellyfinClient> _logger = logger;

    private static HttpRequestMessage CreateRequest(JellyfinSettings settings, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(settings.Host, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("MediaBrowser", $"Token=\"{settings.ApiKey}\"");
        return request;
    }

    private static bool IsProviderKey(string source, string? itemType, string providerKey)
    {
        if (!string.Equals(source, MusicBrainzSource, StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(source, providerKey, StringComparison.OrdinalIgnoreCase);
        }

        return itemType is not null &&
            MusicBrainzProviderKeys.TryGetValue(itemType, out var keys) &&
            keys.Contains(providerKey, StringComparer.OrdinalIgnoreCase);
    }

    private static bool ProviderIdValuesMatch(string expected, string actual)
    {
        if (string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var expectedTail = TrailingSegment(expected);
        return expectedTail.Length > 0 &&
            string.Equals(expectedTail, TrailingSegment(actual), StringComparison.OrdinalIgnoreCase);
    }

    private static string TrailingSegment(string value)
    {
        var trimmed = value.Trim();
        var separator = trimmed.LastIndexOfAny(['/', '\\', ':', '|']);
        return separator < 0 ? trimmed : trimmed.Substring(separator + 1);
    }

    public async Task<SystemInfo> GetSystemInfoAsync(
        JellyfinSettings settings,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(settings, HttpMethod.Get, SystemInfoPath);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new JellyfinAuthenticationException(
                $"Jellyfin returned HTTP {(int)response.StatusCode} for /System/Info.");
        }

        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return new SystemInfo();
        }

        var parsed = JsonSerializer.Deserialize<SystemInfo>(body, JsonOptions);
        return parsed ?? new SystemInfo();
    }

    public async Task<bool> RefreshAllLibrariesAsync(
        JellyfinSettings settings,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(settings, HttpMethod.Post, LibraryRefreshPath);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return InterpretMutation(response, "/Library/Refresh");
    }

    public async Task<bool> RefreshLibraryAsync(
        JellyfinSettings settings,
        string folderId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(folderId))
        {
            throw new ArgumentException("A folder ID is required.", nameof(folderId));
        }

        var path = $"Items/{Uri.EscapeDataString(folderId)}/Refresh" +
            "?Recursive=true&ImageRefreshMode=Default&MetadataRefreshMode=Default";
        using var request = CreateRequest(settings, HttpMethod.Post, path);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return InterpretMutation(response, $"/Items/{folderId}/Refresh");
    }

    public async Task<IReadOnlyList<VirtualFolder>> GetVirtualFoldersAsync(
        JellyfinSettings settings,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(settings, HttpMethod.Get, VirtualFoldersPath);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new JellyfinAuthenticationException(
                $"Jellyfin returned HTTP {(int)response.StatusCode} for /Library/VirtualFolders.");
        }

        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return [];
        }

        var parsed = JsonSerializer.Deserialize<List<VirtualFolder>>(body, JsonOptions);
        return parsed ?? [];
    }

    public async Task<DeepLinkLookupResult> TryFindItemIdByExternalIdsAsync(
        JellyfinSettings settings,
        IReadOnlyDictionary<string, string> externalIds,
        string? title,
        string? parentLibraryId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return new DeepLinkLookupResult(null, DeepLinkLookupStatus.NotFound);
        }

        var expected = new List<KeyValuePair<string, string>>(externalIds.Count);
        foreach (var pair in externalIds)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
            {
                continue;
            }

            expected.Add(pair);
        }

        if (expected.Count == 0)
        {
            return new DeepLinkLookupResult(null, DeepLinkLookupStatus.NotFound);
        }

        var query = "?recursive=true&fields=ProviderIds&searchTerm=" +
            Uri.EscapeDataString(title);

        if (!string.IsNullOrWhiteSpace(parentLibraryId))
        {
            query += "&parentId=" + Uri.EscapeDataString(parentLibraryId);
        }

        var path = ItemsPath + query;

        HttpResponseMessage response;
        try
        {
            using var request = CreateRequest(settings, HttpMethod.Get, path);
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "The Jellyfin /Items search for {Title} failed.", title);
            return new DeepLinkLookupResult(null, DeepLinkLookupStatus.LookupError);
        }

        try
        {
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug(
                    "The Jellyfin /Items search for {Title} returned HTTP {Status}.",
                    title,
                    (int)response.StatusCode);
                return new DeepLinkLookupResult(null, DeepLinkLookupStatus.LookupError);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return new DeepLinkLookupResult(null, DeepLinkLookupStatus.NotFound);
            }

            ItemsQueryResult? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<ItemsQueryResult>(body, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogDebug(ex, "The Jellyfin /Items search for {Title} returned invalid JSON.", title);
                return new DeepLinkLookupResult(null, DeepLinkLookupStatus.LookupError);
            }

            var items = parsed?.Items;
            if (items is null || items.Count == 0)
            {
                return new DeepLinkLookupResult(null, DeepLinkLookupStatus.NotFound);
            }

            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.Id) || item.ProviderIds is null)
                {
                    continue;
                }

                foreach (var providerEntry in item.ProviderIds)
                {
                    if (string.IsNullOrWhiteSpace(providerEntry.Key) ||
                        string.IsNullOrWhiteSpace(providerEntry.Value))
                    {
                        continue;
                    }

                    foreach (var candidate in expected)
                    {
                        if (IsProviderKey(candidate.Key, item.Type, providerEntry.Key) &&
                            ProviderIdValuesMatch(candidate.Value, providerEntry.Value))
                        {
                            return new DeepLinkLookupResult(item.Id, DeepLinkLookupStatus.Resolved);
                        }
                    }
                }
            }

            _logger.LogDebug(
                "The Jellyfin /Items search for {Title} returned {Count} items without provider ids.",
                title,
                items.Count);
            return new DeepLinkLookupResult(null, DeepLinkLookupStatus.NotFound);
        }
        finally
        {
            response.Dispose();
        }
    }

    public async Task<DeepLinkLookupResult> TryFindSeasonIdByExternalIdsAsync(
        JellyfinSettings settings,
        IReadOnlyDictionary<string, string> externalIds,
        string? parentLibraryId,
        CancellationToken cancellationToken)
    {
        var path = ItemsPath + "?recursive=true&fields=ProviderIds&includeItemTypes=Season";
        if (!string.IsNullOrWhiteSpace(parentLibraryId))
        {
            path += "&parentId=" + Uri.EscapeDataString(parentLibraryId);
        }

        ItemsQueryResult? parsed;
        try
        {
            using var request = CreateRequest(settings, HttpMethod.Get, path);
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            parsed = JsonSerializer.Deserialize<ItemsQueryResult>(body, JsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogDebug(ex, "The Jellyfin /Items request for the seasons failed.");
            return new DeepLinkLookupResult(null, DeepLinkLookupStatus.LookupError);
        }

        var match = new MediaServerItemMatch();
        foreach (var item in parsed?.Items ?? [])
        {
            if (string.IsNullOrWhiteSpace(item.Id) || item.ProviderIds is null)
            {
                continue;
            }

            match.Consider(
                item.Id,
                item.Type,
                externalIds,
                source => item.ProviderIds.Where(entry => IsProviderKey(source, item.Type, entry.Key))
                    .Select(entry => entry.Value),
                ProviderIdValuesMatch);
        }

        return match.ItemId is null
            ? new DeepLinkLookupResult(null, DeepLinkLookupStatus.NotFound)
            : new DeepLinkLookupResult(match.ItemId, DeepLinkLookupStatus.Resolved);
    }

    private bool InterpretMutation(HttpResponseMessage response, string description)
    {
        var code = (int)response.StatusCode;
        if (code is >= 200 and < 300)
        {
            return true;
        }

        if (code is >= 400 and < 500)
        {
            _logger.LogInformation("The Jellyfin request {Description} returned HTTP {Status}.", description, code);
            return false;
        }

        response.EnsureSuccessStatusCode();
        return false;
    }
}
