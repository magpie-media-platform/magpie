using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.MediaServers;
using Magpie.Models;
using Magpie.Models.Api;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Sdk.Caching;
using Magpie.Sdk.Integrations;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Emby;

internal sealed class EmbyMediaServerIntegration(
    ICacheFactory cacheFactory,
    ILogger<EmbyMediaServerIntegration> logger,
    IEmbyClient client) :
        IMediaServerIntegration,
        IRefreshableMediaServerIntegration,
        ILinkableMediaServerIntegration,
        IValidatesIntegrationSettings
{
    private static readonly TimeSpan ResolutionCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ServerInfoCacheTtl = TimeSpan.FromHours(1);
    public const string ProviderTypeName = Constants.ProviderTypeName;
    public const string LibraryOptionsFunctionName = "magpieEmby.listLibraries";

    private readonly ILogger<EmbyMediaServerIntegration> _logger = logger;
    private readonly IEmbyClient _client = client;

    private readonly ICache _resolutionCache = cacheFactory.GetOrCreate(
        "emby-item-resolution",
        () => new CachePolicy
        {
            Freshness = ResolutionCacheTtl,
            Retention = ResolutionCacheTtl,
            MaximumEntries = int.MaxValue
        });

    private readonly ICache _serverInfoCache = cacheFactory.GetOrCreate(
        "emby-server-info",
        () => new CachePolicy
        {
            Freshness = ServerInfoCacheTtl,
            Retention = ServerInfoCacheTtl,
            MaximumEntries = int.MaxValue
        });

    public string ProviderType => ProviderTypeName;

    public string DisplayName => Constants.DisplayName;

    public IReadOnlyList<SettingSchemaDefinition> SettingsSchema { get; } =
    [
        new()
        {
            Key = EmbySettings.HostKey,
            Type = DataType.String,
            DisplayName = "Host URL",
            Description = "Base URL of the Emby server (e.g. http://localhost:8096).",
            Required = true,
            Placeholder = "http://localhost:8096",
        },
        new()
        {
            Key = EmbySettings.ApiKeyKey,
            Type = DataType.String,
            DisplayName = "API Key",
            Secret = true,
            Description = "Generated in Emby dashboard -> Advanced -> API Keys.",
            Required = true,
        },
        new()
        {
            Key = LibraryMappings.SettingKey,
            Type = DataType.MappingsList,
            DisplayName = "Library mappings",
            Description =
                "Map Magpie root folders and content types to Emby libraries so refreshes and links " +
                "target the correct library. Leave mappings empty to refresh every library.",
            Required = false,
            RowSchema =
            [
                new()
                {
                    Key = LibraryMappings.MappingRootFolderPathKey,
                    Type = DataType.String,
                    DisplayName = "Root folder",
                    Description = "Root folder this mapping applies to.",
                    Required = true,
                    OptionsSource = new SettingSchemaOptionsSource
                    {
                        Kind = SettingOptionsSourceKind.RootFolders,
                    },
                },
                new()
                {
                    Key = LibraryMappings.MappingContentTypeKey,
                    Type = DataType.String,
                    DisplayName = "Content type",
                    Description = "Content type this mapping applies to.",
                    Required = true,
                    OptionsSource = new SettingSchemaOptionsSource
                    {
                        Kind = SettingOptionsSourceKind.ContentTypes,
                    },
                },
                new()
                {
                    Key = LibraryMappings.MappingServerLibraryIdKey,
                    Type = DataType.String,
                    DisplayName = "Emby library",
                    Description = "Choose a library from the configured Emby server.",
                    Required = true,
                    OptionsSource = new SettingSchemaOptionsSource
                    {
                        Kind = SettingOptionsSourceKind.JSFunction,
                        FunctionName = LibraryOptionsFunctionName,
                    },
                },
            ],
        },
    ];

    private static string DescribeExternalIds(IReadOnlyDictionary<string, string> externalIds)
    {
        var pairs = new List<string>(externalIds.Count);
        foreach (var pair in externalIds)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
            {
                continue;
            }

            pairs.Add(pair.Key + "=" + pair.Value);
        }

        pairs.Sort(StringComparer.Ordinal);
        return pairs.Count == 0 ? "(none)" : string.Join(",", pairs);
    }

    private static string CanonicalizeSettings(EmbySettings parsed)
    {
        var builder = new StringBuilder();
        builder.Append("host=").Append(parsed.Host.AbsoluteUri).Append('\n');
        builder.Append("apiKey=").Append(parsed.ApiKey).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    public Task<IntegrationSettingsValidationResult> ValidateSettingsAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<IntegrationSettingsValidationIssue>();

        if (settings.TryGetValueIgnoringCase(EmbySettings.HostKey, out var host) &&
            !string.IsNullOrWhiteSpace(host) &&
            SettingsExtensions.ParseHost(host) is null)
        {
            issues.Add(new IntegrationSettingsValidationIssue(
                EmbySettings.HostKey,
                SettingsExtensions.InvalidHostMessage));
        }

        return Task.FromResult(new IntegrationSettingsValidationResult
        {
            IsValid = issues.Count == 0,
            Issues = issues
        });
    }

    public async Task<ConfigurationTestResult> TestConnectionAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        EmbySettings parsed;
        try
        {
            parsed = settings.ToEmbySettings();
        }
        catch (ArgumentException ex)
        {
            return new ConfigurationTestResult
            {
                Success = false,
                Message = ex.Message,
                FailureKind = ConfigurationFailureKind.Fatal
            };
        }

        try
        {
            var info = await _client.GetSystemInfoAsync(parsed, cancellationToken).ConfigureAwait(false);
            var name = string.IsNullOrEmpty(info.ServerName) ? "(unknown)" : info.ServerName;
            var version = string.IsNullOrEmpty(info.Version) ? "(unknown)" : info.Version;
            return new ConfigurationTestResult
            {
                Success = true,
                Message = $"Connected to Emby {name} {version}",
                FailureKind = ConfigurationFailureKind.None
            };
        }
        catch (EmbyAuthenticationException)
        {
            return new ConfigurationTestResult
            {
                Success = false,
                Message = "Authentication required or invalid API key",
                FailureKind = ConfigurationFailureKind.Auth
            };
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "The Emby connection test failed for {Host}.", parsed.Host);
            return new ConfigurationTestResult
            {
                Success = false,
                Message = ex.Message,
                FailureKind = ex.StatusCode switch
                {
                    HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests =>
                        ConfigurationFailureKind.Transient,
                    >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError =>
                        ConfigurationFailureKind.Fatal,
                    _ => ConfigurationFailureKind.Transient
                }
            };
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConfigurationTestResult
            {
                Success = false,
                Message = $"Timed out contacting Emby: {ex.Message}",
                FailureKind = ConfigurationFailureKind.Transient
            };
        }
    }

    public async Task<bool> RefreshForContentAsync(
        MediaServer server,
        IReadOnlyDictionary<string, string> contentExternalIds,
        string contentType,
        string rootFolderPath,
        CancellationToken cancellationToken = default)
    {
        EmbySettings parsed;
        try
        {
            parsed = server.Settings.ToEmbySettings();
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "The Emby refresh rejected invalid settings.");
            return false;
        }

        var libraryId = LibraryMappings.MatchLibraryId(
            server.ReadLibraryMappings(_logger),
            contentType,
            rootFolderPath);
        if (libraryId is null)
        {
            return await _client.RefreshAllLibrariesAsync(parsed, cancellationToken).ConfigureAwait(false);
        }

        return await _client
            .RefreshLibraryAsync(
                parsed,
                libraryId,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<Uri?> BuildItemDeepLinkAsync(
        MediaServer server,
        IReadOnlyDictionary<string, string> externalIds,
        string contentType,
        string rootFolderPath,
        string title,
        CancellationToken cancellationToken = default)
    {
        EmbySettings parsed;
        try
        {
            parsed = server.Settings.ToEmbySettings();
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (externalIds.Count == 0)
        {
            return null;
        }

        var mappingRows = server.ReadLibraryMappings(_logger);
        var libraryId = LibraryMappings.MatchLibraryId(mappingRows, contentType, rootFolderPath);
        if (string.IsNullOrWhiteSpace(libraryId))
        {
            libraryId = null;
            _logger.LogDebug(
                "The deep link for Emby server {ServerId} will use a server-wide lookup ({Reason}) for " +
                "{ContentType} under {RootFolderPath}.",
                server.Id,
                mappingRows.Count == 0 ? "no library mappings configured" : "no mapping matches",
                contentType,
                rootFolderPath);
        }

        var itemId = await ResolveItemIdAsync(
                server,
                parsed,
                externalIds,
                contentType,
                title,
                libraryId,
                cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(itemId))
        {
            _logger.LogInformation(
                "The deep link for Emby server {ServerId} found no item in the {Scope} lookup " +
                "for external ids {ExternalIds}.",
                server.Id,
                libraryId is null ? "server-wide" : "library " + libraryId,
                DescribeExternalIds(externalIds));
            return null;
        }

        var serverId = await ResolveServerIdAsync(parsed, cancellationToken).ConfigureAwait(false);
        var baseUrl = parsed.Host.AbsoluteUri.TrimEnd('/');
        var detailsUrl = baseUrl + "/web/index.html#!/item?id=" + Uri.EscapeDataString(itemId) +
            "&serverId=" + Uri.EscapeDataString(serverId);
        return Uri.TryCreate(detailsUrl, UriKind.Absolute, out var detailsUri) ? detailsUri : null;
    }

    private async Task<string> ResolveServerIdAsync(
        EmbySettings parsed,
        CancellationToken cancellationToken)
    {
        var cacheKey = "serverId|" + CanonicalizeSettings(parsed);
        if (_serverInfoCache.TryGet<string>(cacheKey, out var cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        var info = await _client.GetSystemInfoAsync(parsed, cancellationToken).ConfigureAwait(false);
        _serverInfoCache.Set(cacheKey, info.Id);
        return info.Id;
    }

    private async Task<string?> ResolveItemIdAsync(
        MediaServer server,
        EmbySettings parsed,
        IReadOnlyDictionary<string, string> externalIds,
        string contentType,
        string title,
        string? libraryId,
        CancellationToken cancellationToken)
    {
        var cacheKey = JsonSerializer.Serialize(new
        {
            ServerId = server.Id,
            Settings = CanonicalizeSettings(parsed),
            LibraryId = libraryId,
            ContentType = contentType,
            Title = title,
            ExternalIds = externalIds.OrderBy(pair => pair.Key, StringComparer.Ordinal)
        });
        if (_resolutionCache.TryGet<string>(cacheKey, out var cached))
        {
            Telemetry.DeepLinkLookups.Add(
                1,
                Telemetry.ProviderType,
                new KeyValuePair<string, object?>("outcome", "cache_hit"));
            return cached;
        }

        string? itemId;
        try
        {
            itemId = await _client
                .TryFindItemIdByExternalIdsAsync(
                    parsed,
                    externalIds,
                    contentType,
                    title,
                    libraryId,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            Telemetry.DeepLinkLookups.Add(
                1,
                Telemetry.ProviderType,
                new KeyValuePair<string, object?>("outcome", "lookup_error"));
            throw;
        }

        Telemetry.DeepLinkLookups.Add(
            1,
            Telemetry.ProviderType,
            new KeyValuePair<string, object?>("outcome", itemId is null ? "not_found" : "resolved"));
        _resolutionCache.Set(cacheKey, itemId);
        return itemId;
    }
}
