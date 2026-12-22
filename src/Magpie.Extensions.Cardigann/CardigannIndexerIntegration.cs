using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Cardigann.Engine;
using Magpie.Extensions.Cardigann.Engine.Categories;
using Magpie.Extensions.Cardigann.Engine.Session;
using Magpie.Extensions.Cardigann.Engine.Templating;
using Magpie.Extensions.Cardigann.Mapping;
using Magpie.Models;
using Magpie.Models.Api;
using Magpie.Models.Data;
using Magpie.Sdk.Integrations;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Cardigann;

internal sealed class CardigannIndexerIntegration(
    Guid indexerId,
    CardigannDefinition definition,
    IResultParser parser,
    ICardigannSessionManager sessions,
    ILogger<CardigannIndexerIntegration> logger) : IIndexerIntegration
{
    public const string BaseUrlSettingKey = "baseUrl";
    public const string UserAgentSettingKey = "userAgent";

    private const string DefaultUserAgentTemplate = "Magpie-Cardigann/1.0 (+{0})";
    private const int DetailFetchConcurrencyLimit = 4;

    public string ProviderType => definition.Id;

    public string DisplayName => string.IsNullOrWhiteSpace(definition.Name) ? definition.Id : definition.Name;

    public IReadOnlyList<SettingSchemaDefinition> SettingsSchema { get; } =
        definition.Settings.ToSettingSchemaDefinitions(definition.Links);

    public IReadOnlyList<string> SupportedContentTypes { get; } = [];

    public IReadOnlyList<IReadOnlyCollection<string>> SearchFacets { get; } = BuildSearchFacets(definition.Caps);

    public bool SupportsKeywordSearch
    {
        get
        {
            return SearchFacets.Any(facets => facets.Contains("q", StringComparer.OrdinalIgnoreCase));
        }
    }

    private static ConfigurationFailureKind ResolveFailureKind(HttpStatusCode statusCode)
    {
        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ConfigurationFailureKind.Auth,
            HttpStatusCode.NotFound => ConfigurationFailureKind.NotFound,
            HttpStatusCode.RequestTimeout
                or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout => ConfigurationFailureKind.Transient,
            _ => ConfigurationFailureKind.Fatal,
        };
    }

    private static int? ReadPositiveIntCriteria(ReleaseSearchRequest request, string key)
    {
        var value = ReadFirstCriteria(request, key);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
    }

    private static string? ReadFirstCriteria(ReleaseSearchRequest request, string key)
    {
        if (!request.Criteria.TryGetValue(key, out var values))
        {
            return null;
        }

        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static void AddIdSearchVariable(
        IDictionary<string, object?> vars,
        ReleaseSearchRequest request,
        ISet<string> supported)
    {
        if (request.IdSearchParameter is not { } rawParameter ||
            rawParameter.Trim().ToLowerInvariant() is not { Length: > 0 } parameter ||
            !supported.Contains(parameter) ||
            string.IsNullOrWhiteSpace(request.IdSearchValue))
        {
            return;
        }

        var value = request.IdSearchValue.Trim();
        switch (parameter)
        {
            case "imdbid":
                vars[".Query.IMDBID"] = value;
                vars[".Query.IMDBIDShort"] = value.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
                    ? value[2..]
                    : value;
                break;
            case "tvdbid":
                vars[".Query.TVDBID"] = value;
                break;
            case "tmdbid":
                vars[".Query.TMDBID"] = value;
                break;
            case "tvmazeid":
                vars[".Query.TVMazeID"] = value;
                break;
            case "traktid":
                vars[".Query.TraktID"] = value;
                break;
            case "sceneid":
                vars[".Query.SceneID"] = value;
                break;
            case "movieid":
                vars[".Query.MovieID"] = value;
                break;
        }
    }

    private static string RenderSearchPath(
        string template,
        IReadOnlyDictionary<string, object?> variables,
        bool includeQueryValues = true)
    {
        return template.RenderCardigannTemplate(
            variables,
            (variable, value, prefix) =>
            {
                if (!variable.StartsWith(".Config.", StringComparison.Ordinal))
                {
                    return includeQueryValues ? Uri.EscapeDataString(value) : "]:";
                }

                if (prefix.Length == 0 &&
                    ((value.StartsWith("/", StringComparison.Ordinal) &&
                        (value.Length == 1 || value[1] is not ('/' or '\\'))) ||
                        Uri.TryCreate(value, UriKind.Absolute, out var basePrefix) &&
                        basePrefix.Scheme is "http" or "https"))
                {
                    return value;
                }

                var authorityStart = prefix.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8
                    : prefix.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7
                    : prefix.StartsWith("//", StringComparison.Ordinal) ? 2
                    : -1;
                if (authorityStart >= 0 &&
                    prefix.AsSpan(authorityStart).IndexOfAny("/\\?#") < 0 &&
                    value.AsSpan().IndexOfAny("/\\?#@") < 0)
                {
                    return value;
                }

                return Uri.EscapeDataString(value);
            });
    }

    private static bool HasSameAuthority(Uri configuredUri, Uri requestUri)
    {
        try
        {
            return string.Equals(configuredUri.IdnHost, requestUri.IdnHost, StringComparison.Ordinal) &&
                Uri.Compare(
                    configuredUri,
                    requestUri,
                    UriComponents.SchemeAndServer,
                    UriFormat.Unescaped,
                    StringComparison.OrdinalIgnoreCase) == 0;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static Uri EnsureTrailingSlash(Uri uri)
    {
        if (uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal))
        {
            return uri;
        }

        return new Uri(uri.AbsoluteUri + "/", UriKind.Absolute);
    }

    public bool SupportsCategories(IReadOnlyList<string> categories) =>
        ResolveNativeCategories(categories) is not null;

    public async Task<IEnumerable<Release>> SearchAsync(
        ReleaseSearchRequest request,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var solverScope = new SolverRequestScope(request.IsInteractive
            ? SolverRequestKind.Interactive : SolverRequestKind.Background);

        if (ResolveNativeCategories(request.Categories) is null)
        {
            return [];
        }

        var baseUri = ResolveBaseUri(settings);

        if (definition.Login is not null)
        {
            if (definition.Login.Captcha is not null)
            {
                logger.LogDebug(
                    "Cardigann skipped the search for tracker {Tracker} because its captcha login is not " +
                    "supported.",
                    definition.Id);
                return [];
            }

            await EnsureLoginAsync(baseUri, settings, forceRefresh: false, throwOnFailure: true, cancellationToken)
                .ConfigureAwait(false);
        }

        var variables = BuildVariables(request, settings);

        var results = new List<Release>();
        var searchedPaths = 0;
        var tracedActivity = Activity.Current?.OperationName == "magpie.release-query.request"
            ? Activity.Current
            : null;
        var tracedMethods = new List<string>();
        var tracedTargets = new List<string>();
        var tracedBodies = new List<string>();
        for (var pathIndex = 0; pathIndex < definition.Search.Paths.Count; pathIndex++)
        {
            if (results.Count >= request.MaximumResults)
            {
                break;
            }

            var path = definition.Search.Paths[pathIndex];

            var method = ResolveSearchMethod(path.Method, variables);
            var requestUri = method == HttpMethod.Post
                ? BuildRequestUri(baseUri, path, variables, includeParameters: false)
                : BuildRequestUri(baseUri, path, variables);

            var configuredPath = RenderSearchPath(path.Path, variables, includeQueryValues: false);
            if (requestUri is null || requestUri.Scheme is not ("http" or "https") || requestUri.UserInfo.Length > 0 ||
                !Uri.TryCreate(baseUri, configuredPath, out var configuredUri) ||
                !HasSameAuthority(configuredUri, requestUri))
            {
                logger.LogWarning(
                    "Cardigann {Tracker} skipped search path {PathIndex} with disallowed target authority {Target}",
                    definition.Id,
                    pathIndex,
                    requestUri?.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped));
                continue;
            }

            var requestBody = method == HttpMethod.Post ? BuildRequestParameters(path, variables) : null;
            if (tracedActivity is not null)
            {
                tracedMethods.Add(method.Method);
                tracedTargets.Add(requestUri.PathAndQuery);
                if (requestBody is not null)
                {
                    tracedBodies.Add(requestBody);
                }
            }

            var body = await FetchBodyAsync(method, requestUri, requestBody, settings, baseUri, cancellationToken)
                .ConfigureAwait(false);
            searchedPaths++;

            var isJson = string.Equals(path.Response?.Type, "json", StringComparison.OrdinalIgnoreCase);
            var releases = isJson
                ? parser.ParseJson(body, definition, baseUri, variables)
                : parser.Parse(body, definition, baseUri, variables);
            releases = releases.Take(Math.Max(0, request.MaximumResults - results.Count)).ToArray();
            var resolved = isJson || definition.Download is null
                ? releases
                : await ResolveDownloadsAsync(
                        releases,
                        definition.Download,
                        baseUri,
                        settings,
                        variables,
                        cancellationToken)
                    .ConfigureAwait(false);

            results.AddRange(resolved);
        }

        if (searchedPaths == 0 && request.MaximumResults > 0)
        {
            throw new InvalidOperationException($"Cardigann definition {definition.Id} has no usable search path.");
        }

        if (tracedActivity is not null && tracedTargets.Count > 0)
        {
            tracedActivity.SetTag("magpie.request.method", string.Join(" ", tracedMethods));
            tracedActivity.SetTag("magpie.request.target", string.Join(" ", tracedTargets));
            tracedActivity.SetTag(
                "magpie.request.body",
                tracedBodies.Count == 0 ? null : string.Join(" ", tracedBodies));
        }

        return results;
    }

    private static HttpMethod ResolveSearchMethod(string? method, IReadOnlyDictionary<string, object?> variables)
    {
        var resolved = method?.RenderCardigannTemplate(variables).Trim();
        return resolved?.ToLowerInvariant() switch
        {
            null or "" or "get" => HttpMethod.Get,
            "post" => HttpMethod.Post,
            _ => throw new InvalidOperationException($"Cardigann search method '{resolved}' is not supported.")
        };
    }

    private static IReadOnlyList<IReadOnlyCollection<string>> BuildSearchFacets(CapabilitiesBlock caps)
    {
        var facets = new List<IReadOnlyCollection<string>>();
        foreach (var mode in caps.Modes.Values)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var param in mode)
            {
                if (!string.IsNullOrWhiteSpace(param))
                {
                    var name = param.Trim();
                    set.Add(string.Equals(name, "ep", StringComparison.OrdinalIgnoreCase) ? "episode" : name);
                }
            }

            facets.Add(set);
        }

        return facets;
    }

    private IReadOnlyList<string>? ResolveNativeCategories(IReadOnlyList<string> contentCategories)
    {
        var mappings = definition.ResolveCategoryMappings();
        if (mappings.Count == 0)
        {
            return [];
        }

        var indexerCategories = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in mappings)
        {
            if (!string.IsNullOrWhiteSpace(mapping.Cat) && seen.Add(mapping.Cat))
            {
                indexerCategories.Add(mapping.Cat);
            }
        }

        if (indexerCategories.Count == 0)
        {
            return [];
        }

        var narrowed = indexerCategories.NarrowToContentCategories(contentCategories);
        if (narrowed is null)
        {
            return null;
        }

        var nativeIds = new List<string>();
        var seenNative = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var slug in narrowed)
        {
            if (string.IsNullOrWhiteSpace(slug))
            {
                continue;
            }

            foreach (var mapping in mappings)
            {
                if ((string.Equals(mapping.Id, slug, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mapping.Cat, slug, StringComparison.OrdinalIgnoreCase)) &&
                    seenNative.Add(mapping.Id))
                {
                    nativeIds.Add(mapping.Id);
                }
            }
        }

        return nativeIds;
    }

    private async Task<IReadOnlyList<Release>> ResolveDownloadsAsync(
        IReadOnlyList<Release> releases,
        DownloadBlock download,
        Uri baseUri,
        IReadOnlyDictionary<string, string> settings,
        IReadOnlyDictionary<string, object?> variables,
        CancellationToken cancellationToken)
    {
        var resolved = new Release?[releases.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, releases.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = DetailFetchConcurrencyLimit,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
                resolved[index] = await ResolveOneAsync(
                        releases[index],
                        download,
                        baseUri,
                        settings,
                        variables,
                        token)
                    .ConfigureAwait(false))
            .ConfigureAwait(false);

        return [.. resolved.Where(r => r is not null).Cast<Release>()];
    }

    private async Task<Release?> ResolveOneAsync(
        Release release,
        DownloadBlock download,
        Uri baseUri,
        IReadOnlyDictionary<string, string> settings,
        IReadOnlyDictionary<string, object?> variables,
        CancellationToken cancellationToken)
    {
        if (release.InfoUrl is not null &&
            string.Equals(release.InfoUrl.Scheme, "magnet", StringComparison.OrdinalIgnoreCase))
        {
            return release;
        }

        if (release.InfoUrl is null)
        {
            logger.LogWarning(
                "Cardigann detail fetch skipped {Tracker} row {Title} with no detail URL.",
                definition.Id,
                release.Title);
            return null;
        }

        var targetUri = release.InfoUrl;
        var method = string.IsNullOrEmpty(download.Method)
            ? HttpMethod.Get
            : new HttpMethod(download.Method.ToUpperInvariant());

        string body;
        try
        {
            body = await FetchBodyAsync(method, targetUri, null, settings, baseUri, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Cardigann detail fetch skipped {Tracker} row {Title} at {Uri} after a failed request.",
                definition.Id,
                release.Title,
                targetUri);
            return null;
        }

        var extracted = parser.ExtractDownloadTarget(body, download, variables);
        if (string.IsNullOrEmpty(extracted))
        {
            logger.LogWarning(
                "Cardigann detail fetch skipped a {Tracker} row: selector {Selector} missed row {Title} at {Uri}",
                definition.Id,
                download.Selector ?? string.Join(", ", download.Selectors.Select(entry => entry.Selector)),
                release.Title,
                targetUri);
            return null;
        }

        if (!Uri.TryCreate(baseUri, extracted, out var target))
        {
            logger.LogWarning(
                "Cardigann detail fetch skipped a {Tracker} row: URI {Extracted} for row {Title} is not valid",
                definition.Id,
                extracted,
                release.Title);
            return null;
        }

        release.InfoUrl = target;
        parser.ApplyResolvedDownload(release, target);
        return release;
    }

    public async Task<ConfigurationTestResult> TestConnectionAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        using var solverScope = new SolverRequestScope(SolverRequestKind.ConnectionTest);
        var baseUri = ResolveBaseUri(settings);

        try
        {
            if (definition.Login is not null)
            {
                return await TestLoginAsync(baseUri, settings, cancellationToken).ConfigureAwait(false);
            }

            using var response = await sessions.SendAsync(
                SessionKey(baseUri, settings),
                baseUri,
                HttpMethod.Get,
                baseUri,
                formBody: null,
                ResolveUserAgent(settings),
                captureCookies: false,
                cancellationToken)
                .ConfigureAwait(false);

            if ((int)response.StatusCode == 200)
            {
                return new ConfigurationTestResult
                {
                    Success = true,
                    Message = $"Connected to {baseUri} ({(int)response.StatusCode})."
                };
            }

            var cloudflareHint = response.DetectCloudflareChallenge();
            var message = cloudflareHint is null
                ? $"Unexpected status {(int)response.StatusCode} {response.ReasonPhrase} from {baseUri}."
                : $"Cloudflare protection detected at {baseUri}: {cloudflareHint}";
            return new ConfigurationTestResult
            {
                Success = false,
                Message = message,
                FailureKind = cloudflareHint is null
                    ? ResolveFailureKind(response.StatusCode)
                    : ConfigurationFailureKind.Fatal
            };
        }
        catch (SolverBusyException)
        {
            return new ConfigurationTestResult
            {
                Success = false,
                Message = "The challenge solver is busy.",
                FailureKind = ConfigurationFailureKind.Transient
            };
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(
                ex,
                "Cardigann connection test failed for {Tracker} at {BaseUri}",
                definition.Id,
                baseUri);
            return new ConfigurationTestResult
            {
                Success = false,
                Message = $"Network error: {ex.Message}",
                FailureKind = ConfigurationFailureKind.Fatal
            };
        }
        catch (TaskCanceledException ex)
        {
            return new ConfigurationTestResult
            {
                Success = false,
                Message = $"Timed out contacting {baseUri}: {ex.Message}",
                FailureKind = ConfigurationFailureKind.Transient
            };
        }
    }

    public async Task<HttpResponseMessage?> FetchPayloadAsync(
        Uri payloadUrl,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken)
    {
        if (definition.Login is not { Captcha: null })
        {
            return null;
        }

        return await SendWithSessionAsync(
            HttpMethod.Get,
            payloadUrl,
            null,
            settings,
            ResolveBaseUri(settings),
            cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string> FetchBodyAsync(
        HttpMethod method,
        Uri requestUri,
        string? formBody,
        IReadOnlyDictionary<string, string> settings,
        Uri baseUri,
        CancellationToken cancellationToken)
    {
        using var response = await SendWithSessionAsync(
            method,
            requestUri,
            formBody,
            settings,
            baseUri,
            cancellationToken)
            .ConfigureAwait(false);

        var cloudflareHint = response.DetectCloudflareChallenge();
        if (cloudflareHint is not null)
        {
            throw new HttpRequestException(
                $"Cardigann tracker {definition.Id} is behind Cloudflare ({cloudflareHint}) and the " +
                "challenge could not be solved.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Cardigann tracker {definition.Id} returned HTTP {(int)response.StatusCode} for {requestUri}.");
        }

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendWithSessionAsync(
        HttpMethod method,
        Uri requestUri,
        string? formBody,
        IReadOnlyDictionary<string, string> settings,
        Uri baseUri,
        CancellationToken cancellationToken)
    {
        var login = definition.Login is { Captcha: null } ? definition.Login : null;
        var sessionKey = SessionKey(baseUri, settings);
        for (var attempt = 0; ; attempt++)
        {
            var generation = sessions.GetSessionGeneration(sessionKey);
            if (login is not null)
            {
                await EnsureLoginAsync(baseUri, settings, forceRefresh: false, throwOnFailure: true, cancellationToken)
                    .ConfigureAwait(false);
            }

            var response = await sessions.SendAsync(
                sessionKey,
                baseUri,
                method,
                requestUri,
                formBody,
                ResolveUserAgent(settings),
                captureCookies: login is not null,
                cancellationToken)
                .ConfigureAwait(false);
            if (login is null || !HasSameAuthority(baseUri, requestUri) || attempt > 0 ||
                response.DetectCloudflareChallenge() is not null)
            {
                return response;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!sessions.IsLoggedOut(login, response.StatusCode, body))
            {
                return response;
            }

            response.Dispose();
            logger.LogDebug("Cardigann {Tracker} response shows a logged-out session", definition.Id);
            sessions.InvalidateSession(sessionKey, generation);
        }
    }

    private string ResolveUserAgent(IReadOnlyDictionary<string, string> settings)
    {
        return settings.TryGetValue(UserAgentSettingKey, out var ua) &&
            !string.IsNullOrWhiteSpace(ua)
                ? ua
                : string.Format(CultureInfo.InvariantCulture, DefaultUserAgentTemplate, definition.Id);
    }

    private string SessionKey(Uri baseUri, IReadOnlyDictionary<string, string> settings)
    {
        var variables = BuildLoginVariables(settings);
        var credentials = variables.Where(pair =>
                definition.Settings.Any(setting => pair.Key == ".Config." + setting.Name &&
                    setting.Type is "password" or "cookie") ||
                pair.Key.Contains("username", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Contains("api_key", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Contains("passkey", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Contains("token", StringComparison.OrdinalIgnoreCase))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        var identity = credentials.Length == 0 ? string.Empty
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(credentials))));
        return definition.Id + "@" + baseUri.GetLeftPart(UriPartial.Authority) +
            (identity.Length == 0 ? string.Empty : "#" + identity);
    }

    private async Task<CardigannLoginOutcome?> EnsureLoginAsync(
        Uri baseUri,
        IReadOnlyDictionary<string, string> settings,
        bool forceRefresh,
        bool throwOnFailure,
        CancellationToken cancellationToken)
    {
        var login = definition.Login;
        if (login is null)
        {
            return null;
        }

        var variables = BuildLoginVariables(settings);
        var cookieValue = ResolveCookieValue(settings);
        var userAgent = ResolveUserAgent(settings);

        var outcome = await sessions
            .EnsureLoggedInAsync(
                SessionKey(baseUri, settings),
                login,
                baseUri,
                variables,
                cookieValue,
                userAgent,
                forceRefresh,
                cancellationToken)
            .ConfigureAwait(false);

        Telemetry.Logins.Add(
            1,
            new KeyValuePair<string, object?>("indexer_id", indexerId.ToString()),
            new KeyValuePair<string, object?>("outcome", outcome.Success ? "success" : "failure"));

        if (throwOnFailure && !outcome.Success)
        {
            throw outcome.Unreachable
                ? new TimeoutException("Cardigann could not reach the tracker to log in.")
                : new CardigannAuthenticationException("Cardigann tracker login failed.");
        }

        return outcome;
    }

    private async Task<ConfigurationTestResult> TestLoginAsync(
        Uri baseUri,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken)
    {
        if (definition.Login is { Captcha: not null })
        {
            Telemetry.Logins.Add(
                1,
                new KeyValuePair<string, object?>("indexer_id", indexerId.ToString()),
                new KeyValuePair<string, object?>("outcome", "failure"));
            logger.LogWarning(
                "The Cardigann login test failed for tracker {Tracker} because captcha login is not supported.",
                definition.Id);
            return new ConfigurationTestResult
            {
                Success = false,
                Message = $"{definition.Name} requires a captcha to log in, which is not supported in this build.",
                FailureKind = ConfigurationFailureKind.Auth
            };
        }

        var outcome = await EnsureLoginAsync(
                baseUri,
                settings,
                forceRefresh: true,
                throwOnFailure: false,
                cancellationToken)
            .ConfigureAwait(false);
        if (outcome is null || outcome.Success)
        {
            return new ConfigurationTestResult
            {
                Success = true,
                Message = $"Logged in to {definition.Name} at {baseUri}."
            };
        }

        return new ConfigurationTestResult
        {
            Success = false,
            Message = outcome.Message ?? "Login failed.",
            FailureKind = outcome.FailureKind
        };
    }

    private string? ResolveCookieValue(IReadOnlyDictionary<string, string> settings)
    {
        foreach (var setting in definition.Settings)
        {
            if (string.Equals(setting.Type, "cookie", StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(setting.Name) &&
                settings.TryGetValue(setting.Name, out var value) &&
                !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private Dictionary<string, object?> BuildLoginVariables(IReadOnlyDictionary<string, string> settings)
    {
        var vars = new Dictionary<string, object?>();
        AddConfigVariables(vars, settings);
        return vars;
    }

    private Dictionary<string, object?> BuildVariables(
        ReleaseSearchRequest request,
        IReadOnlyDictionary<string, string> settings)
    {
        var query = request.Title ?? string.Empty;
        var vars = new Dictionary<string, object?>()
        {
            [".Keywords"] = query,
            [".Query.Keywords"] = query,
            [".Query.Q"] = query,
            [".Categories"] = string.Empty,
        };
        AddConfigVariables(vars, settings);
        AddScopedQueryVariables(vars, request);
        return vars;
    }

    private void AddConfigVariables(IDictionary<string, object?> vars, IReadOnlyDictionary<string, string> settings)
    {
        foreach (var setting in definition.Settings)
        {
            if (string.IsNullOrEmpty(setting.Name))
            {
                continue;
            }

            var value = settings.TryGetValue(setting.Name, out var configured) && !string.IsNullOrEmpty(configured)
                ? configured
                : setting.Default?.ToString() ?? string.Empty;
            if (setting.Type == "checkbox")
            {
                vars[$".Config.{setting.Name}"] = bool.TryParse(value, out var isChecked) && isChecked
                    ? CardigannTemplateExtensions.TrueVar
                    : null;
            }
            else
            {
                vars[$".Config.{setting.Name}"] = value;
            }
        }
    }

    private void AddScopedQueryVariables(IDictionary<string, object?> vars, ReleaseSearchRequest request)
    {
        var supported = GetSupportedSearchParams();
        var season = ReadPositiveIntCriteria(request, "season");
        var episode = ReadPositiveIntCriteria(request, "episode");

        if (season is > 0 && supported.Contains("season"))
        {
            vars[".Query.Season"] = season.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (episode is > 0 && supported.Contains("ep"))
        {
            vars[".Query.Ep"] = episode.Value.ToString(CultureInfo.InvariantCulture);
            if (season is > 0)
            {
                vars[".Query.Episode"] = string.Format(
                    CultureInfo.InvariantCulture,
                    "S{0:00}E{1:00}",
                    season.Value,
                    episode.Value);
            }
        }

        if (request.Year is > 0 && supported.Contains("year"))
        {
            vars[".Query.Year"] = request.Year.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (ReadFirstCriteria(request, "album") is { } album && supported.Contains("album"))
        {
            vars[".Query.Album"] = album;
        }

        if (ReadFirstCriteria(request, "artist") is { } artist && supported.Contains("artist"))
        {
            vars[".Query.Artist"] = artist;
        }

        if (ReadFirstCriteria(request, "track") is { } track && supported.Contains("track"))
        {
            vars[".Query.Track"] = track;
        }

        if (ReadFirstCriteria(request, "author") is { } author && supported.Contains("author"))
        {
            vars[".Query.Author"] = author;
        }

        AddIdSearchVariable(vars, request, supported);
        AddCategoryVariables(vars, request);
    }

    private void AddCategoryVariables(IDictionary<string, object?> vars, ReleaseSearchRequest request)
    {
        var nativeIds = ResolveNativeCategories(request.Categories);
        if (nativeIds is { Count: > 0 })
        {
            vars[".Categories"] = nativeIds;
        }
    }

    private ISet<string> GetSupportedSearchParams()
    {
        var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mode in definition.Caps.Modes)
        {
            foreach (var param in mode.Value)
            {
                if (!string.IsNullOrWhiteSpace(param))
                {
                    supported.Add(param.Trim());
                }
            }
        }

        return supported;
    }

    private Uri? BuildRequestUri(
        Uri baseUri,
        SearchPath path,
        IReadOnlyDictionary<string, object?> variables,
        bool includeParameters = true)
    {
        var renderedPath = RenderSearchPath(path.Path, variables);
        var parameters = includeParameters ? BuildRequestParameters(path, variables) : string.Empty;
        if (parameters.Length > 0)
        {
            var fragmentIndex = renderedPath.IndexOf('#', StringComparison.Ordinal);
            var pathAndQuery = fragmentIndex >= 0 ? renderedPath[..fragmentIndex] : renderedPath;
            var fragment = fragmentIndex >= 0 ? renderedPath[fragmentIndex..] : string.Empty;
            var separator = pathAndQuery.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            renderedPath = string.Concat(pathAndQuery, separator, parameters, fragment);
        }

        return Uri.TryCreate(baseUri, renderedPath, out var requestUri) ? requestUri : null;
    }

    private string BuildRequestParameters(
        SearchPath path,
        IReadOnlyDictionary<string, object?> variables)
    {
        var inputs = new Dictionary<string, string>();
        foreach (var pair in definition.Search.Inputs)
        {
            inputs[pair.Key] = pair.Value;
        }

        if (path.Inputs is not null)
        {
            foreach (var pair in path.Inputs)
            {
                inputs[pair.Key] = pair.Value;
            }
        }

        var query = new List<string>();
        foreach (var (key, template) in inputs)
        {
            var raw = string.Equals(key, "$raw", StringComparison.Ordinal);
            var value = template.RenderCardigannTemplate(variables, raw ? Uri.EscapeDataString : null);
            if (raw)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    query.Add(value);
                }

                continue;
            }

            query.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}");
        }

        return string.Join("&", query);
    }

    private Uri ResolveBaseUri(IReadOnlyDictionary<string, string> settings)
    {
        if (settings.TryGetValue(BaseUrlSettingKey, out var raw) &&
            !string.IsNullOrWhiteSpace(raw))
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var configured) && configured.Scheme is "http" or "https")
            {
                return EnsureTrailingSlash(configured);
            }

            throw new ArgumentException(
                $"Setting {BaseUrlSettingKey} is not an http or https URL: {raw}.",
                nameof(settings));
        }

        if (!Uri.TryCreate(definition.Links[0], UriKind.Absolute, out var fallback))
        {
            throw new InvalidOperationException($"Cardigann definition {definition.Id} has no usable base URL.");
        }

        return EnsureTrailingSlash(fallback);
    }
}
