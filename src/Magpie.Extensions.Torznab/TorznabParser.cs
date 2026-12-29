using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using Magpie.Models.Data;

namespace Magpie.Extensions.Torznab;

internal static partial class TorznabParser
{
    private const int NoResultsCode = 300;

    public static TorznabCapabilities ParseCapabilities(XDocument document)
    {
        ThrowIfError(document);
        var root = document.Root;
        if (root?.Name.LocalName != "caps")
        {
            throw new FormatException("The response is not a Torznab capabilities document.");
        }

        var modes = root.Element("searching")?.Elements()
            .Where(mode => mode.Attribute("available")?.Value == "yes")
            .ToDictionary(
                mode => mode.Name.LocalName,
                mode => (mode.Attribute("supportedParams")?.Value ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return new TorznabCapabilities
        {
            ServerTitle = root.Element("server")?.Attribute("title")?.Value,
            MaximumResults = ParseCount(root.Element("limits")?.Attribute("max")?.Value) is > 0 and var maximum
                ? maximum
                : null,
            SearchParameters = modes ?? new Dictionary<string, string[]> { ["search"] = ["q"] }
        };
    }

    public static IReadOnlyList<Release> ParseReleases(XDocument document)
    {
        if (document.Root is { Name.LocalName: "error" } error &&
            ParseCount(error.Attribute("code")?.Value) == NoResultsCode)
        {
            return [];
        }

        ThrowIfError(document);
        var channel = document.Root?.Element("channel");
        if (document.Root?.Name.LocalName != "rss" || channel is null)
        {
            throw new FormatException("The response is not a Torznab feed.");
        }

        if (channel.Elements("item").Elements("enclosure")
            .Any(enclosure => enclosure.Attribute("type")?.Value == "application/x-nzb"))
        {
            throw new NotSupportedException("The feed belongs to a Usenet indexer.");
        }

        return [.. channel.Elements("item").Select(ParseRelease).OfType<Release>()];
    }

    private static void ThrowIfError(XDocument document)
    {
        if (document.Root is not { Name.LocalName: "error" } error)
        {
            return;
        }

        throw new TorznabException(
            ParseCount(error.Attribute("code")?.Value) ?? 900,
            error.Attribute("description")?.Value ?? "The indexer reported an error.");
    }

    private static Release? ParseRelease(XElement item)
    {
        var attributes = item.Elements().Where(element => element.Name.LocalName == "attr")
            .ToLookup(
                element => element.Attribute("name")?.Value ?? string.Empty,
                element => element.Attribute("value")?.Value.Trim() ?? string.Empty,
                StringComparer.OrdinalIgnoreCase);
        var title = item.Element("title")?.Value.Trim();
        var link = ParseLink(item.Element("enclosure")?.Attribute("url")?.Value) ??
            ParseLink(item.Element("link")?.Value) ??
            ParseLink(attributes["magneturl"].FirstOrDefault());
        if (string.IsNullOrEmpty(title) || link is null)
        {
            return null;
        }

        var published = DateTimeOffset.TryParse(
            item.Element("pubDate")?.Value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var date);
        var release = new Release
        {
            Title = title,
            Protocol = Constants.TorrentProtocol,
            ExternalId = GetExternalId(item.Element("guid")?.Value.Trim(), link),
            InfoUrl = link,
            Size = ParseSize(
                attributes["size"].FirstOrDefault() ??
                item.Element("size")?.Value ??
                item.Element("enclosure")?.Attribute("length")?.Value),
            PublishDate = published ? date.UtcDateTime : default,
            Categories =
            [
                .. attributes["category"].Concat(item.Elements("category").Select(category => category.Value.Trim()))
                    .Where(category => category.Length > 0).Distinct()
            ],
            Languages = [.. attributes["language"].Where(language => language.Length > 0)],
            Properties = BuildProperties(item, attributes)
        };
        AddExternalIds(release, attributes);
        AddIdentityKey(release, attributes["infohash"].FirstOrDefault());
        return release;
    }

    private static Uri? ParseLink(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        return uri.Scheme switch
        {
            "magnet" => uri,
            "http" or "https" => TorznabSettings.RemoveKey(uri),
            _ => null
        };
    }

    private static string GetExternalId(string? guid, Uri link)
    {
        var id = string.IsNullOrEmpty(guid) ? link.AbsoluteUri : guid;

        return Uri.TryCreate(id, UriKind.Absolute, out _)
            ? "url:" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(id)))
            : id;
    }

    private static string? BuildProperties(XElement item, ILookup<string, string> attributes)
    {
        var properties = new Dictionary<string, object>();
        var seeders = ParseCount(attributes["seeders"].FirstOrDefault());
        AddCount("seeders", seeders);

        AddCount(
            "leechers",
            ParseCount(attributes["leechers"].FirstOrDefault()) ??
            (ParseCount(attributes["peers"].FirstOrDefault()) is { } peers && seeders is not null
                ? Math.Max(0, peers - seeders.Value)
                : null));
        AddCount("grabs", ParseCount(attributes["grabs"].FirstOrDefault() ?? item.Element("grabs")?.Value));
        AddCount("files", ParseCount(attributes["files"].FirstOrDefault() ?? item.Element("files")?.Value));
        foreach (var name in new[] { "downloadvolumefactor", "uploadvolumefactor" })
        {
            if (double.TryParse(
                attributes[name].FirstOrDefault(),
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var factor))
            {
                properties[name] = factor;
            }
        }

        return properties.Count > 0 ? JsonSerializer.Serialize(properties) : null;

        void AddCount(string name, int? count)
        {
            if (count is not null)
            {
                properties[name] = count.Value;
            }
        }
    }

    private static void AddExternalIds(Release release, ILookup<string, string> attributes)
    {
        foreach (var (source, names) in new[]
        {
            ("imdb", new[] { "imdbid", "imdb" }),
            ("tmdb", ["tmdbid", "tmdb"]),
            ("tvdb", ["tvdbid", "tvdb"]),
            ("tvmaze", ["tvmazeid", "tvmaze"]),
            ("tvrage", ["rageid", "rid", "tvrageid"]),
            ("trakt", ["traktid", "trakt"])
        })
        {
            var value = names.SelectMany(name => attributes[name]).FirstOrDefault(id => id.Trim('0').Length > 0);
            if (value is null)
            {
                continue;
            }

            release.ExternalIds.Add(new ExternalId
            {
                Ordinal = release.ExternalIds.Count,
                Source = source,
                Value = source == "imdb" && !value.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
                    ? "tt" + value.PadLeft(7, '0')
                    : value
            });
        }
    }

    private static void AddIdentityKey(Release release, string? infoHash)
    {
        var hash = InfoHash().Match(
            release.InfoUrl!.Scheme == "magnet" ? release.InfoUrl.OriginalString : "urn:btih:" + infoHash);
        if (hash.Success && hash.Groups[1].Value.Trim('0').Length > 0)
        {
            release.IdentityKeys.Add(new ReleaseIdentityKey
            {
                Authority = "btih",
                Value = hash.Groups[1].Value.ToLowerInvariant()
            });
        }
    }

    private static int? ParseCount(string? value)
    {
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;
    }

    private static long? ParseSize(string? value)
    {
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size > 0
            ? size
            : null;
    }

    [GeneratedRegex(@"urn:btih:([0-9a-f]{40})(?![0-9a-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InfoHash();
}
