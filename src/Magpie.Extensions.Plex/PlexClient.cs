using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.MediaServers;
using Magpie.Extensions.Plex.Models;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Plex;

internal sealed class PlexClient(HttpClient http, ILogger<PlexClient> logger) : IPlexClient
{
    private static HttpRequestMessage CreateRequest(PlexSettings settings, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(settings.Host, path));
        request.Headers.Add("X-Plex-Token", settings.Token);
        request.Headers.Add("X-Plex-Client-Identifier", "magpie");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<JsonElement> ReadContainerAsync(
        PlexSettings settings,
        string path,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(settings, HttpMethod.Get, path);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new PlexAuthenticationException($"Plex returned HTTP {(int)response.StatusCode}.");
        }

        response.EnsureSuccessStatusCode();
        try
        {
            var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("MediaContainer", out var container) &&
                container.ValueKind == JsonValueKind.Object)
            {
                return container.Clone();
            }
        }
        catch (JsonException ex)
        {
            throw new HttpRequestException("Plex returned invalid JSON.", ex);
        }

        throw new HttpRequestException("Plex did not return a media container.");
    }

    public async Task<PlexServerIdentity> GetIdentityAsync(
        PlexSettings settings,
        CancellationToken cancellationToken)
    {
        var container = await ReadContainerAsync(settings, string.Empty, cancellationToken).ConfigureAwait(false);
        var id = ReadValue(container, "machineIdentifier");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new HttpRequestException("Plex did not return a machine identifier.");
        }

        return new PlexServerIdentity
        {
            MachineIdentifier = id,
            ServerName = ReadValue(container, "friendlyName") ?? id,
            Version = ReadValue(container, "version")
        };
    }

    public Task<bool> RefreshAllLibrariesAsync(PlexSettings settings, CancellationToken cancellationToken)
    {
        return RefreshAsync(settings, "library/sections/all/refresh", cancellationToken);
    }

    public Task<bool> RefreshLibraryAsync(
        PlexSettings settings,
        string sectionKey,
        CancellationToken cancellationToken)
    {
        return RefreshAsync(
            settings,
            $"library/sections/{Uri.EscapeDataString(sectionKey)}/refresh",
            cancellationToken);
    }

    private async Task<bool> RefreshAsync(PlexSettings settings, string path, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(settings, HttpMethod.Get, path);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 400 and < 500)
        {
            logger.LogInformation("Plex refused the refresh with HTTP {Status}.", (int)response.StatusCode);
            return false;
        }

        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task<IReadOnlyList<PlexSection>> GetSectionsAsync(
        PlexSettings settings,
        CancellationToken cancellationToken)
    {
        var container = await ReadContainerAsync(settings, "library/sections/all", cancellationToken)
            .ConfigureAwait(false);
        if (!container.TryGetProperty("Directory", out _) && ReadValue(container, "size") != "0")
        {
            throw new HttpRequestException("Plex did not return a library list.");
        }

        return Children(container, "Directory").Select(section => new PlexSection
        {
            Key = ReadValue(section, "key"),
            Title = ReadValue(section, "title"),
            Type = ReadValue(section, "type")
        }).ToList();
    }

    public async Task<string?> TryFindItemIdByExternalIdsAsync(
        PlexSettings settings,
        IReadOnlyDictionary<string, string> externalIds,
        string contentType,
        string? title,
        string? parentLibraryId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title) || externalIds.Count == 0)
        {
            return null;
        }

        var path = $"hubs/search?query={Uri.EscapeDataString(title)}&limit=100&includeGuids=1";
        if (!string.IsNullOrWhiteSpace(parentLibraryId))
        {
            path += $"&sectionId={Uri.EscapeDataString(parentLibraryId)}";
        }

        var container = await ReadContainerAsync(settings, path, cancellationToken).ConfigureAwait(false);
        if (!container.TryGetProperty("Hub", out _) && ReadValue(container, "size") is not (null or "0"))
        {
            throw new HttpRequestException("Plex did not return the search results.");
        }

        var items = Children(container, "Hub")
            .SelectMany(hub => Children(hub, "Metadata").Concat(Children(hub, "Directory")));
        var match = new MediaServerItemMatch();
        ConsiderItems(match, items, externalIds, contentType, parentLibraryId);
        if (match.ItemId is null && contentType == "tv")
        {
            // The Plex search limits the episodes with a common title and never returns seasons.
            var library = string.IsNullOrWhiteSpace(parentLibraryId)
                ? "library/all"
                : $"library/sections/{Uri.EscapeDataString(parentLibraryId)}/all";
            var queries = new List<string> { $"type=4&includeGuids=1&title={Uri.EscapeDataString(title)}" };
            if (!externalIds.ContainsKey("imdb"))
            {
                queries.Add("type=3&includeGuids=1");
            }

            foreach (var query in queries)
            {
                var list = await ReadContainerAsync(settings, $"{library}?{query}", cancellationToken)
                    .ConfigureAwait(false);
                ConsiderItems(match, Children(list, "Metadata"), externalIds, contentType, null);
                if (match.ItemId is not null)
                {
                    break;
                }
            }
        }

        return match.ItemId;
    }

    private static void ConsiderItems(
        MediaServerItemMatch match,
        IEnumerable<JsonElement> items,
        IReadOnlyDictionary<string, string> externalIds,
        string contentType,
        string? parentLibraryId)
    {
        foreach (var item in items)
        {
            var type = ReadValue(item, "type");
            if ((contentType == "movie" && type != "movie") ||
                (contentType == "tv" && type is not ("show" or "season" or "episode")))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(parentLibraryId) &&
                ReadValue(item, "librarySectionID") != parentLibraryId)
            {
                continue;
            }

            // A directory key can point to the children of the item.
            var ratingKey = ReadValue(item, "ratingKey");
            var key = string.IsNullOrWhiteSpace(ratingKey)
                ? ReadValue(item, "key")?.Split("/children", 2)[0]
                : $"/library/metadata/{ratingKey}";

            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            // Plex can report the same identifier in both "guid" and "Guid".
            var ids = Children(item, "Guid")
                .Select(guid => ReadValue(guid, "id"))
                .Append(ReadValue(item, "guid"))
                .ToArray();
            match.Consider(
                key,
                type,
                externalIds,
                source => ids.Select(id => ReadProviderId(id, source)),
                StringComparer.OrdinalIgnoreCase.Equals);
        }
    }

    private static string? ReadProviderId(string? guid, string source)
    {
        var separator = guid?.IndexOf("://", StringComparison.Ordinal) ?? -1;
        if (guid is null || separator <= 0)
        {
            return null;
        }

        string[] names = source.ToLowerInvariant() switch
        {
            "musicbrainz" => ["mbid"],
            "tmdb" => ["tmdb", "com.plexapp.agents.themoviedb"],
            "tvdb" => ["tvdb", "com.plexapp.agents.thetvdb"],
            _ => [source, "com.plexapp.agents." + source]
        };
        return names.Contains(guid[..separator], StringComparer.OrdinalIgnoreCase)
            ? guid[(separator + 3)..].Split('?', 2)[0].Trim('/')
            : null;
    }

    private static string? ReadValue(JsonElement element, string key)
    {
        return element.TryGetProperty(key, out var value) &&
            value.ValueKind is JsonValueKind.Number or JsonValueKind.String
                ? value.ToString()
                : null;
    }

    private static IEnumerable<JsonElement> Children(JsonElement parent, string key)
    {
        if (!parent.TryGetProperty(key, out var children))
        {
            yield break;
        }

        if (children.ValueKind != JsonValueKind.Array)
        {
            throw new HttpRequestException($"Plex returned an invalid {key} list.");
        }

        foreach (var child in children.EnumerateArray())
        {
            if (child.ValueKind != JsonValueKind.Object)
            {
                throw new HttpRequestException($"Plex returned an invalid {key} entry.");
            }

            yield return child;
        }
    }
}
