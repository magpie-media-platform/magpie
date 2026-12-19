using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.MediaServers;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Sdk.Diagnostics;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Emby;

internal sealed class EmbyLibraryMappingDiagnostic(
    ILogger<EmbyLibraryMappingDiagnostic> logger,
    ISettingsService settingsService) : IDiagnosticCheck
{
    public const string Id = "emby.config.library-path-mismatch";

    public string DiagnosticCheckId => Id;

    public string Category => "Media Servers";

    public async Task<IReadOnlyList<DiagnosticFinding>> RunAsync(
        DiagnosticContext context,
        CancellationToken cancellationToken = default)
    {
        var instanceName = await settingsService.GetInstanceNameAsync(cancellationToken).ConfigureAwait(false);

        var findings = new List<DiagnosticFinding>();
        foreach (var server in context.MediaServers)
        {
            if (!server.Enabled ||
                !string.Equals(
                    server.ProviderType,
                    Constants.ProviderTypeName,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var mappedPath in ReadMappedRootFolderPaths(server))
            {
                var fullPath = LibraryMappings.FullPath(mappedPath);
                if (fullPath is not null && context.RootFolders.Any(root =>
                    LibraryMappings.FullPath(root.Path) is { } configured &&
                    Path.GetRelativePath(configured, fullPath) == "."))
                {
                    continue;
                }

                var displayPath = fullPath is null ? "(invalid path)" : mappedPath;
                findings.Add(new DiagnosticFinding
                {
                    DiagnosticCheckId = Id,
                    Severity = DiagnosticFindingSeverity.Warning,
                    Title = $"Emby server {server.Name} maps a library to an unknown root folder",
                    Detail =
                        $"The Emby library mapping points to {displayPath}, which is not a configured " +
                        $"{instanceName} root folder. " +
                        "Update the library mapping to use a configured root folder.",
                    AffectedEntity = $"MediaServer:{server.Id}",
                });
            }
        }

        return findings;
    }

    private List<string> ReadMappedRootFolderPaths(MediaServer server)
    {
        var paths = new List<string>();
        foreach (var row in server.ReadLibraryMappings(logger))
        {
            var value = row.TryGetValue(LibraryMappings.MappingRootFolderPathKey, out var mappedPath)
                ? mappedPath
                : null;
            if (!string.IsNullOrWhiteSpace(value))
            {
                paths.Add(value);
            }
        }

        return paths;
    }
}
