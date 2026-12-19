using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Magpie.Models.Data;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.MediaServers;

internal static class LibraryMappings
{
    internal const string SettingKey = "libraryMappings";

    internal const string MappingRootFolderPathKey = "rootFolderPath";

    internal const string MappingContentTypeKey = "contentType";

    internal const string MappingServerLibraryIdKey = "serverLibraryId";

    public static List<Dictionary<string, string>> ReadLibraryMappings(
        this MediaServer server,
        ILogger logger)
    {
        var raw = server.Settings.FirstOrDefault(pair =>
            string.Equals(pair.Key, SettingKey, StringComparison.OrdinalIgnoreCase)).Value;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var rows = new List<Dictionary<string, string>>(document.RootElement.GetArrayLength());
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in element.EnumerateObject())
                {
                    row[property.Name] = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        JsonValueKind.Number => property.Value.GetRawText(),
                        _ => string.Empty,
                    };
                }

                rows.Add(row);
            }

            return rows;
        }
        catch (JsonException ex)
        {
            logger.LogWarning(
                ex,
                "Magpie could not read the library mappings for server {ServerId}.",
                server.Id);
            return [];
        }
    }

    public static string? MatchLibraryId(
        List<Dictionary<string, string>> rows,
        string contentType,
        string rootFolderPath)
    {
        if (string.IsNullOrWhiteSpace(contentType) || FullPath(rootFolderPath) is not { } contentPath)
        {
            return null;
        }

        var bestLength = -1;
        string? match = null;
        foreach (var row in rows)
        {
            if (row.GetValueOrDefault(MappingContentTypeKey) != contentType ||
                FullPath(row.GetValueOrDefault(MappingRootFolderPathKey)) is not { } mappedRoot ||
                mappedRoot.Length <= bestLength)
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(mappedRoot, contentPath);
            if (Path.IsPathRooted(relativePath) || relativePath == ".." ||
                relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            var libraryId = row.GetValueOrDefault(MappingServerLibraryIdKey);
            if (string.IsNullOrWhiteSpace(libraryId))
            {
                continue;
            }

            match = libraryId;
            bestLength = mappedRoot.Length;
        }

        return match;
    }

    public static string? FullPath(string? path)
    {
        try
        {
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
