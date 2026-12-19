using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Emby.Models;
using Magpie.Extensions.MediaServers;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Emby;

internal sealed class EmbyClient(
    HttpClient http,
    ILogger<EmbyClient> logger) : IEmbyClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private const string SystemInfoPath = "System/Info";
    private const string LibraryRefreshPath = "Library/Refresh";
    private const string VirtualFoldersPath = "Library/VirtualFolders/Query";
    private const string ItemsPath = "Items";
    private const string MusicBrainzSource = "musicbrainz";

    private static readonly Dictionary<string, string[]> MusicBrainzProviderKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MusicArtist"] = ["MusicBrainzArtist"],
        ["MusicAlbum"] = ["MusicBrainzReleaseGroup"],
        ["Audio"] = ["MusicBrainzRecording", "MusicBrainzTrack"]
    };

    private readonly HttpClient _http = http;
    private readonly ILogger<EmbyClient> _logger = logger;

    private static HttpRequestMessage CreateRequest(EmbySettings settings, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(settings.Host, path));
        request.Headers.Add("X-Emby-Token", settings.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static bool IsProviderKey(string source, string? itemType, string providerKey)
    {
        if (!string.Equals(source, MusicBrainzSource, StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(source, providerKey, StringComparison.OrdinalIgnoreCase);
        }

        if (itemType is null || !MusicBrainzProviderKeys.TryGetValue(itemType, out var keys))
        {
            return false;
        }

        foreach (var key in keys)
        {
            if (string.Equals(key, providerKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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
        EmbySettings settings,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(settings, HttpMethod.Get, SystemInfoPath);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new EmbyAuthenticationException(
                $"Emby returned HTTP {(int)response.StatusCode} for /System/Info.");
        }

        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var info = ParseResponse<SystemInfo>(body);
        return !string.IsNullOrWhiteSpace(info.Id)
            ? info
            : throw new HttpRequestException("Emby did not return a server ID.");
    }

    private static T ParseResponse<T>(string body) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions) ??
                throw new HttpRequestException("Emby returned an empty response.");
        }
        catch (JsonException ex)
        {
            throw new HttpRequestException("Emby returned invalid JSON.", ex);
        }
    }

    private static IReadOnlyList<T> ParseItems<T>(string body) where T : class
    {
        var items = ParseResponse<ItemsQueryResult<T>>(body).Items;
        return items is null || items.Exists(static item => item is null)
            ? throw new HttpRequestException("Emby returned an invalid item list.")
            : items;
    }

    public async Task<bool> RefreshAllLibrariesAsync(
        EmbySettings settings,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(settings, HttpMethod.Post, LibraryRefreshPath);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return InterpretMutation(response, "/Library/Refresh");
    }

    public async Task<bool> RefreshLibraryAsync(
        EmbySettings settings,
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
        EmbySettings settings,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(settings, HttpMethod.Get, VirtualFoldersPath);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new EmbyAuthenticationException(
                $"Emby returned HTTP {(int)response.StatusCode} for /{VirtualFoldersPath}.");
        }

        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseItems<VirtualFolder>(body);
    }

    public async Task<string?> TryFindItemIdByExternalIdsAsync(
        EmbySettings settings,
        IReadOnlyDictionary<string, string> externalIds,
        string contentType,
        string? title,
        string? parentLibraryId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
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
            return null;
        }

        // Emby has a different MusicBrainz key for each kind of music item.
        var ids = expected.SelectMany(pair =>
            pair.Key.Equals(MusicBrainzSource, StringComparison.OrdinalIgnoreCase)
                ? MusicBrainzProviderKeys.Values.SelectMany(keys => keys).Select(key => $"{key}.{pair.Value}")
                : [$"{pair.Key}.{pair.Value}"]);
        var query = "?recursive=true&fields=ProviderIds&AnyProviderIdEquals=" +
            Uri.EscapeDataString(string.Join(',', ids));
        var types = contentType switch
        {
            "movie" => "Movie",
            "tv" => "Series,Season,Episode",
            "music" => string.Join(',', MusicBrainzProviderKeys.Keys),
            _ => null
        };
        if (types is not null)
        {
            query += "&IncludeItemTypes=" + types;
        }

        if (!string.IsNullOrWhiteSpace(parentLibraryId))
        {
            query += "&parentId=" + Uri.EscapeDataString(parentLibraryId);
        }

        var path = ItemsPath + query;

        using var request = CreateRequest(settings, HttpMethod.Get, path);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var items = ParseItems<ItemSummary>(body);
        var match = new MediaServerItemMatch();
        foreach (var item in items)
        {
            if ((contentType == "movie" && item.Type != "Movie") ||
                (contentType == "tv" && item.Type is not ("Series" or "Season" or "Episode")) ||
                string.IsNullOrWhiteSpace(item.Id) || item.ProviderIds is null)
            {
                continue;
            }

            // Shows, seasons and episodes can have the same number. Only an IMDb id on both sides tells them apart.
            var hasImdbIds = externalIds.ContainsKey("imdb") &&
                item.ProviderIds.Keys.Contains("imdb", StringComparer.OrdinalIgnoreCase);
            if (item.Type is "Series" or "Episode" && !hasImdbIds &&
                !string.Equals(item.Name, title, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            match.Consider(
                item.Id,
                item.Type,
                expected,
                source => item.ProviderIds.Where(entry => IsProviderKey(source, item.Type, entry.Key))
                    .Select(entry => entry.Value),
                ProviderIdValuesMatch);
        }

        return match.ItemId;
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
            _logger.LogInformation("The Emby request {Description} returned HTTP {Status}.", description, code);
            return false;
        }

        response.EnsureSuccessStatusCode();
        return false;
    }
}
