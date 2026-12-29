using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Authentication;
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

namespace Magpie.Extensions.Newznab;

internal sealed class NewznabIndexerIntegration(
    NewznabPreset preset,
    INewznabClient client,
    ILogger<NewznabIndexerIntegration> logger) :
    IIndexerIntegration,
    IValidatesIntegrationSettings
{
    private readonly ConcurrentDictionary<string, NewznabCapabilities> _capabilities = new();
    private readonly NewznabPreset _preset = preset;
    private readonly INewznabClient _client = client;
    private readonly ILogger<NewznabIndexerIntegration> _logger = logger;

    public string ProviderType => _preset.ProviderType;

    public string DisplayName => _preset.DisplayName;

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
        ["tvrageid", "q", "season", "episode"],
    ];

    public IReadOnlyList<SettingSchemaDefinition> SettingsSchema { get; } = BuildSettingsSchema(preset);

    public Task<IntegrationSettingsValidationResult> ValidateSettingsAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<IntegrationSettingsValidationIssue>();

        try
        {
            _ = NewznabSettings.Parse(settings, _preset);
        }
        catch (ArgumentException ex)
        {
            var key = ex.Message.Contains(NewznabSettings.BaseUrlKey, StringComparison.Ordinal)
                ? NewznabSettings.BaseUrlKey
                : ex.Message.Contains(NewznabSettings.ApiPathKey, StringComparison.Ordinal)
                    ? NewznabSettings.ApiPathKey
                    : NewznabSettings.ApiKeyKey;
            issues.Add(new IntegrationSettingsValidationIssue(key, ex.Message));
        }

        return Task.FromResult(new IntegrationSettingsValidationResult
        {
            IsValid = issues.Count == 0,
            Issues = issues,
        });
    }

    public async Task<IEnumerable<Release>> SearchAsync(
        ReleaseSearchRequest request,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        var parsed = NewznabSettings.Parse(settings, _preset);
        if (request.MaximumResults <= 0 ||
            request.IdSearchParameter is not null &&
            (string.IsNullOrWhiteSpace(request.IdSearchParameter) || string.IsNullOrWhiteSpace(request.IdSearchValue)))
        {
            return [];
        }

        var cacheKey = BuildCapsUri(parsed).AbsoluteUri;
        if (!_capabilities.TryGetValue(cacheKey, out var caps))
        {
            caps = await GetCapabilitiesAsync(parsed, cancellationToken).ConfigureAwait(false);
            _capabilities[cacheKey] = caps;
        }

        var categories = MapCategories(request.Categories);
        var search = ResolveSearchTypeAndIdentifiers(request, categories, caps);
        var searchUri = BuildSearchUri(parsed, request, caps, categories, search);
        if (searchUri is null)
        {
            return [];
        }

        var responseString = await _client.GetStringAsync(searchUri, parsed, cancellationToken).ConfigureAwait(false);
        var document = XDocument.Parse(responseString);

        var releases = NewznabXmlParser.ParseReleases(document, parsed);
        return releases.Where(release => !ConflictsWithSearch(release, search.IdParam, search.IdValue))
            .Take(request.MaximumResults);
    }

    public async Task<ConfigurationTestResult> TestConnectionAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        NewznabSettings parsed;
        try
        {
            parsed = NewznabSettings.Parse(settings, _preset);
        }
        catch (ArgumentException ex)
        {
            return new ConfigurationTestResult
            {
                Success = false,
                Message = ex.Message,
                FailureKind = ConfigurationFailureKind.Fatal,
            };
        }

        try
        {
            var caps = await GetCapabilitiesAsync(parsed, cancellationToken).ConfigureAwait(false);
            string[] searchTypes = ["search", "movie", "tvsearch", "music", "book"];
            var probeType = searchTypes.FirstOrDefault(caps.SupportsKeyword) ??
                searchTypes.FirstOrDefault(type => type switch
                {
                    "movie" => caps.GetParameters(type)?.Any(IsMovieIdentifier) == true,
                    "tvsearch" => caps.GetParameters(type)?.Any(IsIdentifierParameter) == true,
                    _ => false,
                });
            if (probeType is null)
            {
                return new ConfigurationTestResult
                {
                    Success = false,
                    Message = "The indexer has no supported search mode.",
                    FailureKind = ConfigurationFailureKind.Fatal,
                };
            }

            var probe = new UriBuilder(parsed.EndpointUri)
            {
                Query = $"t={probeType}&limit=1&apikey={Uri.EscapeDataString(parsed.ApiKey)}",
            };

            var feed = await _client.GetStringAsync(probe.Uri, parsed, cancellationToken).ConfigureAwait(false);
            _ = NewznabXmlParser.ParseReleases(XDocument.Parse(feed));
            var label = !string.IsNullOrWhiteSpace(caps.ServerTitle)
                ? caps.ServerTitle
                : _preset.DisplayName;

            return new ConfigurationTestResult
            {
                Success = true,
                Message = $"Connected to {label}",
                FailureKind = ConfigurationFailureKind.None,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is NewznabAuthenticationException or NewznabException or
            HttpRequestException or OperationCanceledException or FormatException or XmlException or
            NotSupportedException or InvalidOperationException)
        {
            var kind = ex switch
            {
                NewznabAuthenticationException => ConfigurationFailureKind.Auth,
                NewznabException { Code: >= 100 and <= 103 or 401 or 403 } => ConfigurationFailureKind.Auth,
                NewznabException { Code: 408 or 410 or 429 or >= 500 and < 600 or 900 } =>
                    ConfigurationFailureKind.Transient,
                NewznabException { Code: 300 or 404 } => ConfigurationFailureKind.NotFound,
                HttpRequestException or OperationCanceledException => ConfigurationFailureKind.Transient,
                _ => ConfigurationFailureKind.Fatal,
            };

            _logger.LogWarning("The Newznab connection test failed for {Endpoint} ({Kind}).", parsed.EndpointUri, kind);
            return new ConfigurationTestResult
            {
                Success = false,
                Message = kind switch
                {
                    ConfigurationFailureKind.Auth => "Incorrect user credentials",
                    _ when ex is HttpRequestException { InnerException: AuthenticationException } =>
                        "The secure connection failed. Check the certificate, or use http.",
                    _ when ex is HttpRequestException => "The server is not reachable.",
                    _ when ex is InvalidOperationException => ex.Message,
                    _ when ex is NotSupportedException => "This is a torrent feed. Use Torznab for this indexer.",
                    _ when ex is NewznabException { Code: 410 } => "The indexer is disabled. Enable it in Prowlarr.",
                    _ when ex is NewznabException { Code: 404 } =>
                        "The server has no API at this address. Check the base URL and the API path.",
                    ConfigurationFailureKind.Transient => "The indexer is temporarily unavailable.",
                    _ when ex is NewznabException { Code: 910 } => "The indexer API is disabled.",
                    _ => "The server did not return a valid Newznab response.",
                },
                FailureKind = kind,
            };
        }
    }

    private async Task<NewznabCapabilities> GetCapabilitiesAsync(
        NewznabSettings settings,
        CancellationToken cancellationToken)
    {
        var xml = await _client.GetStringAsync(BuildCapsUri(settings), settings, cancellationToken)
            .ConfigureAwait(false);
        return NewznabXmlParser.ParseCapabilities(XDocument.Parse(xml));
    }

    public async Task<HttpResponseMessage?> FetchPayloadAsync(
        Uri payloadUrl,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        var parsed = NewznabSettings.Parse(settings, _preset);
        if (!parsed.Serves(payloadUrl))
        {
            return NewznabXmlParser.NeedsApiKey(payloadUrl)
                ? throw new InvalidOperationException(
                    $"The download link uses the address {payloadUrl.GetLeftPart(UriPartial.Authority)}, but the " +
                    "base URL does not. Use that address in the base URL if it belongs to the indexer.")
                : null;
        }

        var link = new UriBuilder(payloadUrl) { Scheme = parsed.BaseUrl.Scheme, Port = parsed.BaseUrl.Port };
        var uri = NewznabXmlParser.WithApiKey(link.Uri, parsed);
        return await _client.GetAsync(uri, parsed, cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<SettingSchemaDefinition> BuildSettingsSchema(NewznabPreset preset)
    {
        var generic = preset.ProviderType == Constants.ProviderTypeId;
        return
        [
            new()
            {
                Key = NewznabSettings.ApiKeyKey,
                Type = DataType.String,
                DisplayName = "API Key",
                Description = $"API key for your {preset.DisplayName} account.",
                Required = true,
                Secret = true,
            },
            new()
            {
                Key = NewznabSettings.BaseUrlKey,
                Type = DataType.String,
                DisplayName = "Base URL",
                Description = $"Base URL of {preset.DisplayName}.",
                DefaultValue = preset.DefaultBaseUrl,
                Required = generic,
                Placeholder = "https://indexer.example.com",
            },
            new()
            {
                Key = NewznabSettings.ApiPathKey,
                Type = DataType.String,
                DisplayName = "API Path",
                Description = $"Relative path to the API endpoint (defaults to {preset.DefaultApiPath}).",
                DefaultValue = preset.DefaultApiPath,
            },
        ];
    }

    private static Uri BuildCapsUri(NewznabSettings settings)
    {
        return new UriBuilder(settings.EndpointUri)
        {
            Query = $"t=caps&apikey={Uri.EscapeDataString(settings.ApiKey)}",
        }.Uri;
    }

    private static bool ConflictsWithSearch(Release release, string? parameter, string? value)
    {
        if (parameter is null || value is null)
        {
            return false;
        }

        // The host credits all results with the query ID. Never add that ID to a contradictory result.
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
        NewznabSettings settings,
        ReleaseSearchRequest request,
        NewznabCapabilities capabilities,
        IReadOnlyList<string> mappedCategories,
        (string SearchType, string? IdParam, string? IdValue) search)
    {
        var queryParams = new List<string>
        {
            $"apikey={Uri.EscapeDataString(settings.ApiKey)}",
            "extended=1",
        };

        var (searchType, idParam, idVal) = search;

        if (searchType == "tvsearch" && idParam is not null &&
            (request.IdSearchParameter is not null || request.IdSearchLevelSlug is not null) && !IsShowSearch(request))
        {
            return null;
        }

        var season = request.Criteria.GetValueOrDefault("season")?.FirstOrDefault();
        var episode = request.Criteria.GetValueOrDefault("episode")?.FirstOrDefault() ??
            request.Criteria.GetValueOrDefault("ep")?.FirstOrDefault();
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
        var code = EpisodeCode(season, episode);
        if (title is not null && idParam is null && !string.IsNullOrEmpty(code))
        {
            var label = episode is null && title.EndsWith($"Season {season}", StringComparison.OrdinalIgnoreCase)
                ? $"Season {season}"
                : code;
            if (title.Length > label.Length && title.EndsWith(label, StringComparison.OrdinalIgnoreCase))
            {
                title = title[..^label.Length].TrimEnd();
            }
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
                if (code is null)
                {
                    return null;
                }

                title = $"{title} {code}";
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
            queryParams.Add($"season={(season == "0" ? "00" : Uri.EscapeDataString(season))}");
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

        return new UriBuilder(settings.EndpointUri) { Query = string.Join("&", queryParams) }.Uri;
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
        NewznabCapabilities capabilities)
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
}
