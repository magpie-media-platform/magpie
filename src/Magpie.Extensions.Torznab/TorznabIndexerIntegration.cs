using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

using Magpie.Models;
using Magpie.Models.Api;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Sdk.Integrations;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Torznab;

internal sealed class TorznabIndexerIntegration(
    IHttpClientFactory httpClientFactory,
    ILogger<TorznabIndexerIntegration> logger) : IIndexerIntegration, IValidatesIntegrationSettings
{
    private const int MaximumRedirects = 5;
    private const int IncorrectParameterCode = 201;
    private const int ApiDisabledCode = 910;

    public string ProviderType => Constants.ProviderTypeId;

    public string DisplayName => Constants.DisplayName;

    public IReadOnlyList<string> SupportedContentTypes { get; } = [];

    public bool SupportsKeywordSearch => true;

    public IReadOnlyList<IReadOnlyCollection<string>> SearchFacets { get; } =
    [
        ["q", "season", "episode"],
        ["imdbid", "q", "season", "episode"],
        ["tmdbid", "q", "season", "episode"],
        ["tvdbid", "q", "season", "episode"],
        ["tvmazeid", "q", "season", "episode"],
        ["traktid", "q", "season", "episode"],
        ["tvrageid", "q", "season", "episode"]
    ];

    public IReadOnlyList<SettingSchemaDefinition> SettingsSchema { get; } =
    [
        new()
        {
            Key = TorznabSettings.BaseUrlKey,
            Type = DataType.String,
            DisplayName = "Feed URL",
            Description = "The Torznab feed of one indexer, as Jackett or Prowlarr shows it.",
            Required = true,
            Placeholder = "http://jackett:9117/api/v2.0/indexers/example/results/torznab"
        },
        new()
        {
            Key = TorznabSettings.ApiKeyKey,
            Type = DataType.String,
            DisplayName = "API Key",
            Description = "The API key of Jackett, Prowlarr, or the indexer. Leave empty if the feed needs no key.",
            Secret = true
        }
    ];

    public Task<IntegrationSettingsValidationResult> ValidateSettingsAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        var problem = TorznabSettings.FindProblem(settings);
        return Task.FromResult(new IntegrationSettingsValidationResult
        {
            IsValid = problem is null,
            Issues = problem is null
                ? []
                : [new IntegrationSettingsValidationIssue(TorznabSettings.BaseUrlKey, problem)]
        });
    }

    public async Task<IEnumerable<Release>> SearchAsync(
        ReleaseSearchRequest request,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var parsed = TorznabSettings.Parse(settings);
        if (request.MaximumResults <= 0 ||
            request.IdSearchParameter is not null &&
            (string.IsNullOrWhiteSpace(request.IdSearchParameter) || string.IsNullOrWhiteSpace(request.IdSearchValue)))
        {
            return [];
        }

        var capabilities = TorznabParser.ParseCapabilities(
            await GetAsync(BuildUri(parsed, "t=caps"), cancellationToken).ConfigureAwait(false));
        var categories = MapCategories(request.Categories);
        var search = ResolveSearchTypeAndIdentifiers(request, categories, capabilities);
        var uri = BuildSearchUri(parsed, request, capabilities, categories, search);
        if (uri is null)
        {
            return [];
        }

        var releases = TorznabParser.ParseReleases(await GetAsync(uri, cancellationToken).ConfigureAwait(false));
        return releases.Where(release => !ConflictsWithSearch(release, search.IdParam, search.IdValue))
            .Take(request.MaximumResults);
    }

    public async Task<ConfigurationTestResult> TestConnectionAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        if (TorznabSettings.FindProblem(settings) is { } problem)
        {
            return Failed(problem, ConfigurationFailureKind.Fatal);
        }

        var parsed = TorznabSettings.Parse(settings);
        try
        {
            var capabilities = TorznabParser.ParseCapabilities(
                await GetAsync(BuildUri(parsed, "t=caps"), cancellationToken).ConfigureAwait(false));
            string[] searchTypes = ["search", "movie", "tvsearch", "music", "book"];
            if (searchTypes.FirstOrDefault(capabilities.SupportsKeyword) is not { } searchType)
            {
                return Failed("The indexer has no supported search mode.", ConfigurationFailureKind.Fatal);
            }

            var feed = await GetAsync(BuildUri(parsed, $"t={searchType}&limit=1"), cancellationToken)
                .ConfigureAwait(false);
            _ = TorznabParser.ParseReleases(feed);
            return new ConfigurationTestResult
            {
                Success = true,
                Message = $"Connected to {capabilities.ServerTitle ?? Constants.DisplayName}"
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TorznabException or HttpRequestException or OperationCanceledException or
            FormatException or XmlException or NotSupportedException)
        {
            logger.LogWarning(ex, "The Torznab connection test failed for {Endpoint}", parsed.EndpointUri);
            return ex switch
            {
                TorznabException { Code: >= 100 and <= 103 } or
                    HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
                    Failed("The server rejected the API key.", ConfigurationFailureKind.Auth),
                TorznabException { Code: ApiDisabledCode } =>
                    Failed("The indexer API is disabled.", ConfigurationFailureKind.Fatal),
                TorznabException { Code: IncorrectParameterCode } =>
                    Failed(
                        "The server does not have this indexer, or it is not configured.",
                        ConfigurationFailureKind.NotFound),
                HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
                    Failed(
                        "The secure connection failed. Check the certificate, or use http.",
                        ConfigurationFailureKind.Transient),
                HttpRequestException
                {
                    StatusCode: >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest
                } =>
                    Failed(
                        "The server redirects to another address. Use the final address of the feed, with http or " +
                        "https as needed.",
                        ConfigurationFailureKind.Fatal),
                NotSupportedException =>
                    Failed(
                        "This is a Usenet feed. Use the feed of a torrent indexer.",
                        ConfigurationFailureKind.Fatal),
                HttpRequestException { StatusCode: HttpStatusCode.NotFound } =>
                    Failed("The server has no feed at this URL.", ConfigurationFailureKind.NotFound),
                FormatException or XmlException =>
                    Failed(
                        "The address did not return a Torznab feed. Copy the feed URL from Jackett or Prowlarr.",
                        ConfigurationFailureKind.Fatal),
                TorznabException or HttpRequestException { StatusCode: not null } =>
                    Failed(
                        "The server could not search this indexer. Check the indexer in Jackett or Prowlarr.",
                        ConfigurationFailureKind.Transient),
                OperationCanceledException =>
                    Failed(
                        "The server did not answer in time. Test the indexer in Jackett or Prowlarr.",
                        ConfigurationFailureKind.Transient),
                _ => Failed("The server is not reachable.", ConfigurationFailureKind.Transient)
            };
        }
    }

    public async Task<HttpResponseMessage?> FetchPayloadAsync(
        Uri payloadUrl,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        var parsed = TorznabSettings.Parse(settings);
        if (!parsed.Serves(payloadUrl))
        {
            return TorznabSettings.NeedsKey(payloadUrl)
                ? throw new InvalidOperationException(
                    $"The download link uses the address {payloadUrl.GetLeftPart(UriPartial.Authority)}, but the " +
                    "feed URL does not. Search again. If the address stays the same, use it in the feed URL.")
                : null;
        }

        using var client = httpClientFactory.CreateClient(Constants.HttpClientName);
        var uri = parsed.AddKey(payloadUrl);
        for (var redirects = 0; ; redirects++)
        {
            var response = await client.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode >= HttpStatusCode.BadRequest)
            {
                response.Dispose();
                throw new HttpRequestException(
                    response.StatusCode == HttpStatusCode.Unauthorized
                        ? "The server rejected the API key."
                        : $"The server could not download the release (HTTP {(int)response.StatusCode}). " +
                            "Check the indexer in Jackett or Prowlarr.",
                    null,
                    response.StatusCode);
            }

            if (response.Headers.Location is not { } location ||
                new Uri(uri, location) is not { Scheme: "http" or "https" } target ||
                redirects == MaximumRedirects)
            {
                if (response.Content.Headers.ContentType?.MediaType == "text/html" && response.IsSuccessStatusCode)
                {
                    response.Dispose();
                    throw new InvalidOperationException(
                        "The download returned a web page. Allow the download address without a sign-in, " +
                        "or check the indexer in Jackett or Prowlarr.");
                }

                return response;
            }

            response.Dispose();
            if (parsed.Exposes(target))
            {
                throw new InvalidOperationException(
                    $"The server redirects the download to {target.GetLeftPart(UriPartial.Authority)}. " +
                    "Allow the download address without a sign-in.");
            }

            uri = target;
        }
    }

    private static ConfigurationTestResult Failed(string message, ConfigurationFailureKind kind)
    {
        return new() { Success = false, Message = message, FailureKind = kind };
    }

    private static Uri BuildUri(TorznabSettings settings, string query)
    {
        return new UriBuilder(settings.EndpointUri)
        {
            Query = settings.ApiKey.Length == 0
                ? query
                : $"{query}&apikey={Uri.EscapeDataString(settings.ApiKey)}"
        }.Uri;
    }

    private static bool ConflictsWithSearch(Release release, string? parameter, string? value)
    {
        if (parameter is null || value is null)
        {
            return false;
        }

        foreach (var id in release.ExternalIds)
        {
            if (parameter != id.Source + "id")
            {
                continue;
            }

            var actual = id.Value.Trim();
            if (parameter == "imdbid" && actual.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
            {
                actual = actual[2..];
            }

            if (!string.Equals(actual.TrimStart('0'), value.TrimStart('0'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Uri? BuildSearchUri(
        TorznabSettings settings,
        ReleaseSearchRequest request,
        TorznabCapabilities capabilities,
        IReadOnlyList<string> mappedCategories,
        (string SearchType, string? IdParam, string? IdValue) search)
    {
        var queryParams = new List<string>();
        var (searchType, idParam, idVal) = search;

        if (searchType == "tvsearch" && idParam is not null &&
            (request.IdSearchParameter is not null || request.IdSearchLevelSlug is not null) && !IsShowSearch(request))
        {
            return null;
        }

        var season = request.Criteria.GetValueOrDefault("season")?.FirstOrDefault();
        var episode = request.Criteria.GetValueOrDefault("episode")?.FirstOrDefault() ??
            request.Criteria.GetValueOrDefault("ep")?.FirstOrDefault();
        if (idParam is not null && season?.Trim('0').Length == 0)
        {
            return null;
        }

        var parameters = capabilities.GetParameters(searchType);
        if (idParam == "tvrageid" && parameters?.Contains("rid", StringComparer.OrdinalIgnoreCase) == true)
        {
            idParam = "rid";
        }

        if (idParam is not null && (string.IsNullOrWhiteSpace(idVal) ||
            parameters?.Contains(idParam, StringComparer.OrdinalIgnoreCase) != true))
        {
            return null;
        }

        var hasTvLabel = request.IdSearchParameter is not null && searchType == "tvsearch" && season is not null &&
            string.Equals(
                request.Title,
                episode is null ? $"Season {season}" : EpisodeCode(season, episode),
                StringComparison.OrdinalIgnoreCase);
        var useTitle = !string.IsNullOrWhiteSpace(request.Title) && !hasTvLabel;
        var title = useTitle ? request.Title : null;
        if (title is not null && idParam is null && EpisodeCode(season, episode) is { Length: > 0 } label)
        {
            foreach (var suffix in new[] { label, episode is null ? $"Season {season}" : label })
            {
                if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    title = title[..^suffix.Length].TrimEnd();
                    break;
                }
            }

            title = $"{title} {label}";
            season = null;
            episode = null;
        }

        if (parameters is null || useTitle && !capabilities.SupportsKeyword(searchType) ||
            parameters.Length > 0 &&
            (season is not null && !parameters.Contains("season", StringComparer.OrdinalIgnoreCase) ||
             episode is not null && !parameters.Contains("ep", StringComparer.OrdinalIgnoreCase)))
        {
            if (idParam is not null || string.IsNullOrWhiteSpace(title) || !capabilities.SupportsKeyword("search"))
            {
                return null;
            }

            searchType = "search";
            if (season is not null || episode is not null)
            {
                return null;
            }
        }

        queryParams.Add($"t={searchType}");

        if (title is not null)
        {
            if (request.Year.HasValue &&
                searchType == "movie" &&
                parameters?.Contains("year", StringComparer.OrdinalIgnoreCase) == true &&
                !title.Contains(request.Year.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                queryParams.Add($"year={request.Year.Value}");
            }

            queryParams.Add($"q={Uri.EscapeDataString(title)}");
        }

        if (searchType == "tvsearch" && season is not null)
        {
            queryParams.Add($"season={Uri.EscapeDataString(season)}");
        }

        if (searchType == "tvsearch" && episode is not null)
        {
            queryParams.Add($"ep={Uri.EscapeDataString(episode)}");
        }

        if (!string.IsNullOrEmpty(idParam) && !string.IsNullOrEmpty(idVal))
        {
            queryParams.Add($"{idParam}={Uri.EscapeDataString(idVal)}");
        }

        if (mappedCategories.Count > 0)
        {
            queryParams.Add($"cat={string.Join(",", mappedCategories)}");
        }

        var limit = Math.Min(request.MaximumResults, capabilities.MaximumResults ?? request.MaximumResults);
        queryParams.Add($"limit={limit}");

        return BuildUri(settings, string.Join('&', queryParams));
    }

    private static string? EpisodeCode(string? season, string? episode)
    {
        var code = string.Empty;
        if (season is not null)
        {
            if (!int.TryParse(season, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return null;
            }

            code = $"S{number:D2}";
        }

        if (episode is not null)
        {
            if (!int.TryParse(episode, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return null;
            }

            code += $"E{number:D2}";
        }

        return code;
    }

    private static bool IsShowSearch(ReleaseSearchRequest request)
    {
        if (request.IdSearchLevelSlug is { } level)
        {
            return string.Equals(level, "show", StringComparison.OrdinalIgnoreCase);
        }

        return request.Criteria.TryGetValue("season", out var seasons) &&
            seasons.Count > 0 && !string.IsNullOrWhiteSpace(seasons[0]);
    }

    private static bool IsMovieIdentifier(string key)
    {
        return key.ToLowerInvariant() is "imdbid" or "tmdbid" or "traktid";
    }

    private static bool IsIdentifierParameter(string key)
    {
        return IsMovieIdentifier(key) || key.ToLowerInvariant() is "tvdbid" or "tvmazeid" or "tvrageid" or "rid";
    }

    private static (string SearchType, string? IdParam, string? IdValue) ResolveSearchTypeAndIdentifiers(
        ReleaseSearchRequest request,
        IReadOnlyList<string> categories,
        TorznabCapabilities capabilities)
    {
        var idParam = request.IdSearchParameter?.Trim().ToLowerInvariant();
        var idVal = request.IdSearchValue?.Trim();
        if (idParam is null)
        {
            foreach (var (key, values) in request.Criteria)
            {
                if (IsIdentifierParameter(key) && values.Count > 0 && !string.IsNullOrWhiteSpace(values[0]))
                {
                    idParam = key.ToLowerInvariant();
                    idVal = values[0].Trim();
                    break;
                }
            }
        }

        if (idParam == "rid")
        {
            idParam = "tvrageid";
        }

        if (idParam == "imdbid" && idVal?.StartsWith("tt", StringComparison.OrdinalIgnoreCase) == true)
        {
            idVal = idVal[2..];
        }

        var level = request.IdSearchLevelSlug?.ToLowerInvariant();
        if (idParam is not null && level is "show" or "season" or "episode" ||
            idParam is "tvdbid" or "tvmazeid" or "tvrageid" ||
            request.Criteria.ContainsKey("season") ||
            request.Criteria.ContainsKey("ep") ||
            request.Criteria.ContainsKey("episode") ||
            categories.Any(c => c.StartsWith("5", StringComparison.Ordinal)))
        {
            return ("tvsearch", idParam, idVal);
        }

        var mode = categories.FirstOrDefault()?[0] switch
        {
            '2' => "movie",
            '3' => "music",
            '7' => "book",
            _ when level == "movie" && idParam is not null => "movie",
            _ when idParam is "imdbid" or "tmdbid" => "movie",
            _ when idParam == "traktid" => "tvsearch",
            _ => "search",
        };

        if (request.IdSearchParameter is null && request.IdSearchLevelSlug is null && request.Categories.Count == 0 &&
            idParam is not null && IsMovieIdentifier(idParam) &&
            capabilities.GetParameters(mode)?.Contains(idParam, StringComparer.OrdinalIgnoreCase) != true)
        {
            mode = mode == "movie" ? "tvsearch" : "movie";
        }

        return (mode, idParam, idVal);
    }

    private static IReadOnlyList<string> MapCategories(IReadOnlyList<string> categories)
    {
        if (categories.Count == 0)
        {
            return [];
        }

        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cat in categories)
        {
            if (string.IsNullOrWhiteSpace(cat))
            {
                continue;
            }

            var trimmed = cat.Trim();
            if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id >= 1000)
            {
                mapped.Add(trimmed);
                continue;
            }

            var lower = trimmed.ToLowerInvariant();
            var idStr = lower switch
            {
                "movie" or "movies" => "2000",
                "tv" or "television" => "5000",
                "audio" or "music" => "3000",
                "pc" => "4000",
                "book" or "books" or "ebook" => "7000",
                "console" => "1000",
                "adult" or "xxx" => "6000",
                _ => null,
            };

            if (idStr is not null)
            {
                mapped.Add(idStr);
            }

            if (lower is "book" or "books")
            {
                mapped.Add("3030");
            }
        }

        return [.. mapped];
    }

    private async Task<XDocument> GetAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient(Constants.HttpClientName);
        using var response = await client.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return XDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
    }
}
