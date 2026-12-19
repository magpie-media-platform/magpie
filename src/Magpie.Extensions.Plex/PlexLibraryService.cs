using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Plex.Models;
using Magpie.Models;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Plex;

internal sealed class PlexLibraryService(
    IMediaServerService mediaServerService,
    IPlexClient client,
    ILogger<PlexLibraryService> logger)
{
    public async Task<PlexLibrariesResult> ListLibrariesAsync(
        Guid? mediaServerId,
        IReadOnlyDictionary<string, string>? settings,
        CancellationToken cancellationToken)
    {
        settings ??= new Dictionary<string, string>();
        var stored = mediaServerId is null
            ? new Dictionary<string, string>()
            : await mediaServerService.ResolveSettingsAsync(
                mediaServerId,
                new Dictionary<string, string>(),
                cancellationToken).ConfigureAwait(false);

        stored.TryGetValueIgnoringCase(PlexSettings.HostKey, out var savedHost);
        settings.TryGetValueIgnoringCase(PlexSettings.TokenKey, out var credential);
        if (!settings.TryGetValueIgnoringCase(PlexSettings.HostKey, out var rawHost))
        {
            if (!string.IsNullOrWhiteSpace(credential))
            {
                return new PlexLibrariesResult { FailureKind = ConfigurationFailureKind.Fatal };
            }

            rawHost = savedHost;
        }

        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return new PlexLibrariesResult();
        }

        if (string.IsNullOrWhiteSpace(credential))
        {
            if (!string.Equals(rawHost.TrimEnd('/'), savedHost.TrimEnd('/'), StringComparison.Ordinal))
            {
                return new PlexLibrariesResult { FailureKind = ConfigurationFailureKind.Fatal };
            }

            if (!stored.TryGetValueIgnoringCase(PlexSettings.TokenKey, out credential) ||
                string.IsNullOrWhiteSpace(credential))
            {
                return new PlexLibrariesResult();
            }
        }

        var merged = new Dictionary<string, string>
        {
            [PlexSettings.HostKey] = rawHost,
            [PlexSettings.TokenKey] = credential
        };

        PlexSettings parsed;
        try
        {
            parsed = merged.ToPlexSettings();
        }
        catch (ArgumentException ex)
        {
            logger.LogWarning(ex, "The Plex library listing received invalid settings.");
            return new PlexLibrariesResult { FailureKind = ConfigurationFailureKind.Fatal };
        }

        IReadOnlyList<PlexSection> sections;
        try
        {
            sections = await client.GetSectionsAsync(parsed, cancellationToken).ConfigureAwait(false);
        }
        catch (PlexAuthenticationException ex)
        {
            logger.LogWarning(ex, "Plex at {Host} refused the token for the library listing.", parsed.Host);
            return new PlexLibrariesResult { FailureKind = ConfigurationFailureKind.Auth };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The Plex library listing failed for {Host}.", parsed.Host);
            return new PlexLibrariesResult { FailureKind = ConfigurationFailureKind.Transient };
        }

        var options = new List<SettingSchemaOption>(sections.Count);
        foreach (var section in sections)
        {
            if (string.IsNullOrWhiteSpace(section.Key))
            {
                continue;
            }

            options.Add(new SettingSchemaOption
            {
                Value = section.Key,
                Label = string.IsNullOrWhiteSpace(section.Title) ? section.Key : section.Title,
                Description = section.Type
            });
        }

        return new PlexLibrariesResult { Options = options };
    }
}
