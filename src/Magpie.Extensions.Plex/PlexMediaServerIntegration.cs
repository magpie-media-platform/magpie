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

namespace Magpie.Extensions.Plex;

internal sealed class PlexMediaServerIntegration(
    ICacheFactory cacheFactory,
    ILogger<PlexMediaServerIntegration> logger,
    IPlexClient client) :
        IMediaServerIntegration,
        IRefreshableMediaServerIntegration,
        ILinkableMediaServerIntegration,
        IValidatesIntegrationSettings
{
    private static readonly TimeSpan ResolutionCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan IdentityCacheTtl = TimeSpan.FromHours(1);
    public const string ProviderTypeName = Constants.ProviderTypeName;
    public const string LibraryOptionsFunctionName = "magpiePlex.listLibraries";

    private readonly ILogger<PlexMediaServerIntegration> _logger = logger;
    private readonly IPlexClient _client = client;

    private readonly ICache _resolutionCache = cacheFactory.GetOrCreate(
        "plex-item-resolution",
        () => new CachePolicy
        {
            Freshness = ResolutionCacheTtl,
            Retention = ResolutionCacheTtl,
            MaximumEntries = int.MaxValue
        });

    private readonly ICache _identityCache = cacheFactory.GetOrCreate(
        "plex-server-identity",
        () => new CachePolicy
        {
            Freshness = IdentityCacheTtl,
            Retention = IdentityCacheTtl,
            MaximumEntries = int.MaxValue
        });

    public string ProviderType => ProviderTypeName;

    public string DisplayName => Constants.DisplayName;

    public IReadOnlyList<SettingSchemaDefinition> SettingsSchema { get; } =
    [
        new()
        {
            Key = PlexSettings.HostKey,
            Type = DataType.String,
            DisplayName = "Host URL",
            Description = "Base URL of the Plex server (e.g. http://localhost:32400).",
            Required = true,
            Placeholder = "http://localhost:32400",
        },
        new()
        {
            Key = PlexSettings.TokenKey,
            Type = DataType.String,
            DisplayName = "Token",
            Secret = true,
            Description = "Plex authentication token (X-Plex-Token).",
            Required = true,
        },
        new()
        {
            Key = LibraryMappings.SettingKey,
            Type = DataType.MappingsList,
            DisplayName = "Library mappings",
            Description =
                "Map Magpie root folders and content types to Plex libraries so refreshes and links " +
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
                    DisplayName = "Plex library",
                    Description = "Choose a library from the configured Plex server.",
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

    private static string CanonicalizeSettings(PlexSettings parsed)
    {
        var builder = new StringBuilder();
        builder.Append("host=").Append(parsed.Host.AbsoluteUri).Append('\n');
        builder.Append("token=").Append(parsed.Token).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    public Task<IntegrationSettingsValidationResult> ValidateSettingsAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<IntegrationSettingsValidationIssue>();

        if (settings.TryGetValueIgnoringCase(PlexSettings.HostKey, out var host) &&
            !string.IsNullOrWhiteSpace(host) &&
            SettingsExtensions.ParseHost(host) is null)
        {
            issues.Add(new IntegrationSettingsValidationIssue(
                PlexSettings.HostKey,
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
        PlexSettings parsed;
        try
        {
            parsed = settings.ToPlexSettings();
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
            var info = await _client.GetIdentityAsync(parsed, cancellationToken).ConfigureAwait(false);
            await _client.GetSectionsAsync(parsed, cancellationToken).ConfigureAwait(false);
            var name = string.IsNullOrEmpty(info.ServerName) ? "(unknown)" : info.ServerName;
            var version = string.IsNullOrEmpty(info.Version) ? "(unknown)" : info.Version;
            return new ConfigurationTestResult
            {
                Success = true,
                Message = $"Connected to Plex {name} {version}",
                FailureKind = ConfigurationFailureKind.None
            };
        }
        catch (PlexAuthenticationException)
        {
            return new ConfigurationTestResult
            {
                Success = false,
                Message = "Authentication required or invalid token",
                FailureKind = ConfigurationFailureKind.Auth
            };
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "The Plex connection test failed for {Host}.", parsed.Host);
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
                Message = $"Timed out contacting Plex: {ex.Message}",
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
        PlexSettings parsed;
        try
        {
            parsed = server.Settings.ToPlexSettings();
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "The Plex refresh rejected invalid settings.");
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
        PlexSettings parsed;
        try
        {
            parsed = server.Settings.ToPlexSettings();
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
                "The deep link for Plex server {ServerId} will use a server-wide lookup ({Reason}) for " +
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
                "The deep link for Plex server {ServerId} found no item in the {Scope} lookup " +
                "for external ids {ExternalIds}.",
                server.Id,
                libraryId is null ? "server-wide" : "library " + libraryId,
                DescribeExternalIds(externalIds));
            return null;
        }

        var machineId = await ResolveMachineIdentifierAsync(parsed, cancellationToken).ConfigureAwait(false);
        var baseUrl = parsed.Host.AbsoluteUri.TrimEnd('/');
        var detailsUrl = baseUrl + "/web/index.html#!/server/" +
            Uri.EscapeDataString(machineId) + "/details?key=" + Uri.EscapeDataString(itemId);
        return Uri.TryCreate(detailsUrl, UriKind.Absolute, out var detailsUri) ? detailsUri : null;
    }

    private async Task<string> ResolveMachineIdentifierAsync(
        PlexSettings parsed,
        CancellationToken cancellationToken)
    {
        var cacheKey = "machineId|" + CanonicalizeSettings(parsed);
        if (_identityCache.TryGet<string>(cacheKey, out var cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        var identity = await _client.GetIdentityAsync(parsed, cancellationToken).ConfigureAwait(false);
        _identityCache.Set(cacheKey, identity.MachineIdentifier);
        return identity.MachineIdentifier;
    }

    private async Task<string?> ResolveItemIdAsync(
        MediaServer server,
        PlexSettings parsed,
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
