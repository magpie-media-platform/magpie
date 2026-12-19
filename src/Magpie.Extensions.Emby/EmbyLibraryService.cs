using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Emby.Models;
using Magpie.Models;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Emby;

internal sealed class EmbyLibraryService(
    IMediaServerService mediaServerService,
    IEmbyClient client,
    ILogger<EmbyLibraryService> logger)
{
    public async Task<EmbyLibrariesResult> ListLibrariesAsync(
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

        stored.TryGetValueIgnoringCase(EmbySettings.HostKey, out var savedHost);
        settings.TryGetValueIgnoringCase(EmbySettings.ApiKeyKey, out var credential);
        if (!settings.TryGetValueIgnoringCase(EmbySettings.HostKey, out var rawHost))
        {
            if (!string.IsNullOrWhiteSpace(credential))
            {
                return new EmbyLibrariesResult { FailureKind = ConfigurationFailureKind.Fatal };
            }

            rawHost = savedHost;
        }

        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return new EmbyLibrariesResult();
        }

        if (string.IsNullOrWhiteSpace(credential))
        {
            if (!string.Equals(rawHost.TrimEnd('/'), savedHost.TrimEnd('/'), StringComparison.Ordinal))
            {
                return new EmbyLibrariesResult { FailureKind = ConfigurationFailureKind.Fatal };
            }

            if (!stored.TryGetValueIgnoringCase(EmbySettings.ApiKeyKey, out credential) ||
                string.IsNullOrWhiteSpace(credential))
            {
                return new EmbyLibrariesResult();
            }
        }

        var merged = new Dictionary<string, string>
        {
            [EmbySettings.HostKey] = rawHost,
            [EmbySettings.ApiKeyKey] = credential
        };

        EmbySettings parsed;
        try
        {
            parsed = merged.ToEmbySettings();
        }
        catch (ArgumentException ex)
        {
            logger.LogWarning(ex, "The Emby library listing received invalid settings.");
            return new EmbyLibrariesResult { FailureKind = ConfigurationFailureKind.Fatal };
        }

        IReadOnlyList<VirtualFolder> folders;
        try
        {
            folders = await client.GetVirtualFoldersAsync(parsed, cancellationToken).ConfigureAwait(false);
        }
        catch (EmbyAuthenticationException ex)
        {
            logger.LogWarning(ex, "Emby at {Host} refused the API key for the library listing.", parsed.Host);
            return new EmbyLibrariesResult { FailureKind = ConfigurationFailureKind.Auth };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The Emby library listing failed for {Host}.", parsed.Host);
            return new EmbyLibrariesResult { FailureKind = ConfigurationFailureKind.Transient };
        }

        var options = new List<SettingSchemaOption>(folders.Count);
        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder.ItemId))
            {
                continue;
            }

            options.Add(new SettingSchemaOption
            {
                Value = folder.ItemId,
                Label = string.IsNullOrWhiteSpace(folder.Name) ? folder.ItemId : folder.Name,
                Description = folder.CollectionType
            });
        }

        return new EmbyLibrariesResult { Options = options };
    }
}
