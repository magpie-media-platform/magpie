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

namespace Magpie.Extensions.Newznab;

internal static class NewznabXmlParser
{
    private const string KeyPlaceholder = "%7Bapikey%7D";

    public static bool TryDetectError(XDocument document, out NewznabError? error)
    {
        error = null;
        if (document.Root is null)
        {
            return false;
        }

        var errorElement = string.Equals(document.Root.Name.LocalName, "error", StringComparison.OrdinalIgnoreCase)
            ? document.Root
            : document.Root.Descendants().FirstOrDefault(e =>
                string.Equals(e.Name.LocalName, "error", StringComparison.OrdinalIgnoreCase));

        if (errorElement is null)
        {
            return false;
        }

        var codeRaw = errorElement.Attribute("code")?.Value;
        var description = errorElement.Attribute("description")?.Value ?? "Unknown indexer error";

        if (int.TryParse(codeRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
        {
            error = new NewznabError(code, description);
            return true;
        }

        error = new NewznabError(900, description);
        return true;
    }

    public static NewznabCapabilities ParseCapabilities(XDocument document)
    {
        if (TryDetectError(document, out var error))
        {
            throw new NewznabException(error!.Code, "The indexer rejected the capabilities request.");
        }

        var root = document.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "caps", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("The response is not a valid Newznab capabilities document.");
        }

        var serverElement = root.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, "server", StringComparison.OrdinalIgnoreCase));

        var serverTitle = serverElement?.Attribute("title")?.Value;
        var maximum = root.Elements().FirstOrDefault(e => e.Name.LocalName == "limits")?.Attribute("max")?.Value;

        var searchModes = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var searchingElement = root.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, "searching", StringComparison.OrdinalIgnoreCase));

        if (searchingElement is null || !searchingElement.HasElements)
        {
            searchModes["search"] = ["q"];
        }
        else
        {
            foreach (var child in searchingElement.Elements())
            {
                var available = child.Attribute("available")?.Value;
                if (string.Equals(available, "yes", StringComparison.OrdinalIgnoreCase))
                {
                    var parameters = child.Attribute("supportedParams")?.Value ?? string.Empty;
                    searchModes[child.Name.LocalName] = parameters.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(parameter => parameter.Trim()).ToArray();
                }
            }
        }

        return new NewznabCapabilities
        {
            ServerTitle = serverTitle,
            MaximumResults = int.TryParse(maximum, NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) &&
                limit > 0 ? limit : null,
            SearchParameters = searchModes,
        };
    }

    public static IReadOnlyList<Release> ParseReleases(XDocument document, NewznabSettings? settings = null)
    {
        if (TryDetectError(document, out var error))
        {
            if (error!.Code == 300)
            {
                return [];
            }

            if (error.Code is >= 100 and <= 103)
            {
                throw new NewznabAuthenticationException(error.Code, "The indexer rejected the credentials.");
            }

            throw new NewznabException(error.Code, "The indexer rejected the search.");
        }

        var channel = document.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "channel");
        if (document.Root?.Name.LocalName != "rss" || channel is null)
        {
            throw new FormatException("The response is not a Newznab RSS feed.");
        }

        var items = channel.Elements()
            .Where(e => string.Equals(e.Name.LocalName, "item", StringComparison.OrdinalIgnoreCase));

        if (items.Any(item => item.Elements().Any(element => element.Name.LocalName == "enclosure" &&
            element.Attribute("type")?.Value == "application/x-bittorrent")))
        {
            throw new NotSupportedException("The feed belongs to a torrent indexer.");
        }

        var releases = new List<Release>();
        foreach (var item in items)
        {
            var title = item.Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "title", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();

            if (string.IsNullOrEmpty(title))
            {
                continue;
            }

            var rawGuid = item.Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "guid", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();

            var linkElement = item.Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "link", StringComparison.OrdinalIgnoreCase));
            var enclosureElement = item.Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "enclosure", StringComparison.OrdinalIgnoreCase));

            var enclosure = ParsePayloadUrl(enclosureElement?.Attribute("url")?.Value, settings);
            var link = ParsePayloadUrl(linkElement?.Value, settings);
            var infoUri = enclosure ?? link;

            if (settings is not null && enclosure is not null && link is not null &&
                !settings.Serves(enclosure) &&
                settings.Serves(link) &&
                (link.Query.TrimStart('?').Split('&').Contains("t=get", StringComparer.OrdinalIgnoreCase) ||
                 link.AbsolutePath.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase) ||
                 link.AbsolutePath.Contains("/rss/nzb/", StringComparison.OrdinalIgnoreCase)))
            {
                infoUri = link;
            }

            if (infoUri is null)
            {
                continue;
            }

            var attrs = item.Elements()
                .Where(e => string.Equals(e.Name.LocalName, "attr", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var attrLookup = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var attr in attrs)
            {
                var name = attr.Attribute("name")?.Value;
                var value = attr.Attribute("value")?.Value;
                if (string.IsNullOrEmpty(name) || value is null)
                {
                    continue;
                }

                if (!attrLookup.TryGetValue(name, out var list))
                {
                    list = [];
                    attrLookup[name] = list;
                }

                list.Add(value);
            }

            var guid = string.IsNullOrWhiteSpace(rawGuid) ? First(attrLookup, "guid")?.Trim() : rawGuid;

            var size = ParseSize(enclosureElement, attrLookup);
            var publishDate = ParsePublishDate(item, attrLookup);
            var categories = ExtractCategories(item, attrLookup);
            var languages = attrLookup.TryGetValue("language", out var langs)
                ? langs.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList()
                : [];

            var properties = BuildPropertiesJson(attrLookup);

            var release = new Release
            {
                Title = title,
                Protocol = Constants.UsenetProtocol,
                ExternalId = GetExternalId(guid, infoUri),
                InfoUrl = infoUri,
                Size = size,
                PublishDate = publishDate,
                Categories = categories,
                Languages = languages,
                Properties = properties,
            };

            CaptureExternalIds(release, attrLookup);
            releases.Add(release);
        }

        return releases;
    }

    private static string GetExternalId(string? guid, Uri payloadUrl)
    {
        if (!string.IsNullOrWhiteSpace(guid))
        {
            if (guid.IndexOfAny(['?', '&', '#']) < 0 &&
                !guid.Contains("://", StringComparison.Ordinal) &&
                !guid.StartsWith("//", StringComparison.Ordinal))
            {
                return guid;
            }

            if (Uri.TryCreate(payloadUrl, guid, out var reference) && reference.Scheme is "http" or "https")
            {
                payloadUrl = StripApiKey(reference);
            }
        }

        using var hash = SHA256.Create();
        var bytes = Encoding.UTF8.GetBytes(payloadUrl.AbsoluteUri);
        return "url:" + Convert.ToBase64String(hash.ComputeHash(bytes));
    }

    private static Uri? ParsePayloadUrl(string? value, NewznabSettings? settings)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        if (settings is not null)
        {
            var key = Regex.Escape(Uri.EscapeDataString(settings.ApiKey));
            uri = new Uri(Regex.Replace(uri.AbsoluteUri, $"(?<=[^/]/|=){key}(?=[/&#]|$)", KeyPlaceholder));
        }

        return StripApiKey(uri);
    }

    internal static bool NeedsApiKey(Uri uri)
    {
        return uri.AbsoluteUri.Contains(KeyPlaceholder, StringComparison.Ordinal) ||
            uri.Query.TrimStart('?').Split('&').Any(part => part is "r=" or "apikey=");
    }

    internal static Uri StripApiKey(Uri uri)
    {
        return WithApiKey(uri, null);
    }

    internal static Uri WithApiKey(Uri uri, NewznabSettings? settings)
    {
        if (settings is not null && uri.AbsoluteUri.Contains(KeyPlaceholder, StringComparison.Ordinal))
        {
            return new Uri(uri.AbsoluteUri.Replace(
                KeyPlaceholder,
                Uri.EscapeDataString(settings.ApiKey),
                StringComparison.Ordinal));
        }

        var path = uri.AbsolutePath.Split('&');
        var pathKey = path.Skip(1).Any(part =>
        {
            var name = Uri.UnescapeDataString(part.Split('=', 2)[0]);
            return name.Equals("r", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("apikey", StringComparison.OrdinalIgnoreCase);
        });

        var parts = new List<string>();
        string? keyName = null;
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in pathKey ? path.Skip(1).Concat(query) : query)
        {
            var name = Uri.UnescapeDataString(part.Split('=', 2)[0]);
            if (name.Equals("r", StringComparison.OrdinalIgnoreCase))
            {
                keyName = "r";
            }
            else if (name.Equals("apikey", StringComparison.OrdinalIgnoreCase))
            {
                keyName ??= "apikey";
            }
            else
            {
                parts.Add(part);
            }
        }

        var payloadPath = pathKey ? path[0] : uri.AbsolutePath;
        var separator = payloadPath.LastIndexOf('/');
        if (settings is not null && keyName == "r" && separator >= 0 && separator < payloadPath.Length - 1 &&
            payloadPath[..separator].EndsWith("/rss/nzb", StringComparison.OrdinalIgnoreCase))
        {
            var id = Uri.EscapeDataString(Uri.UnescapeDataString(payloadPath[(separator + 1)..]));
            return new UriBuilder(settings.EndpointUri)
            {
                Query = $"t=get&id={id}&apikey={Uri.EscapeDataString(settings.ApiKey)}",
            }.Uri;
        }

        if (keyName is not null || settings is not null)
        {
            parts.Add($"{keyName ?? "apikey"}={Uri.EscapeDataString(settings?.ApiKey ?? string.Empty)}");
        }

        return new UriBuilder(uri)
        {
            Path = payloadPath,
            Query = string.Join("&", parts),
            Fragment = string.Empty,
            UserName = string.Empty,
            Password = string.Empty,
        }.Uri;
    }

    private static string? First(IReadOnlyDictionary<string, List<string>> attrs, string key)
    {
        return attrs.TryGetValue(key, out var list) && list.Count > 0 ? list[0] : null;
    }

    private static long? ParseSize(
        XElement? enclosure,
        IReadOnlyDictionary<string, List<string>> attrs)
    {
        var rawSize = First(attrs, "size") ?? enclosure?.Attribute("length")?.Value;
        return long.TryParse(rawSize, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size)
            ? size
            : null;
    }

    private static DateTime ParsePublishDate(
        XElement item,
        IReadOnlyDictionary<string, List<string>> attrs)
    {
        var pubDateRaw = item.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, "pubDate", StringComparison.OrdinalIgnoreCase))
            ?.Value?.Trim();

        if (!string.IsNullOrWhiteSpace(pubDateRaw) &&
            DateTimeOffset.TryParse(
                pubDateRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsedOffset))
        {
            return parsedOffset.UtcDateTime;
        }

        var usenetDateRaw = First(attrs, "usenetdate");
        if (!string.IsNullOrWhiteSpace(usenetDateRaw) &&
            DateTimeOffset.TryParse(
                usenetDateRaw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var usenetOffset))
        {
            return usenetOffset.UtcDateTime;
        }

        return default;
    }

    private static List<string> ExtractCategories(
        XElement item,
        IReadOnlyDictionary<string, List<string>> attrs)
    {
        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (attrs.TryGetValue("category", out var attrCats))
        {
            foreach (var cat in attrCats)
            {
                if (!string.IsNullOrWhiteSpace(cat))
                {
                    categories.Add(cat.Trim());
                }
            }
        }

        var itemCats = item.Elements()
            .Where(e => string.Equals(e.Name.LocalName, "category", StringComparison.OrdinalIgnoreCase));
        foreach (var cat in itemCats)
        {
            if (!string.IsNullOrWhiteSpace(cat.Value))
            {
                categories.Add(cat.Value.Trim());
            }
        }

        return [.. categories];
    }

    private static void CaptureExternalIds(
        Release release,
        IReadOnlyDictionary<string, List<string>> attrs)
    {
        var rageId = First(attrs, "rid") ?? First(attrs, "rageid") ?? First(attrs, "tvrageid") ??
            First(attrs, "tvrage");
        AddExternalId(release, "imdb", First(attrs, "imdb") ?? First(attrs, "imdbid"));
        AddExternalId(release, "tmdb", First(attrs, "tmdb") ?? First(attrs, "tmdbid"));
        AddExternalId(release, "tvdb", First(attrs, "tvdb") ?? First(attrs, "tvdbid"));
        AddExternalId(release, "tvmaze", First(attrs, "tvmaze") ?? First(attrs, "tvmazeid"));
        AddExternalId(release, "tvrage", rageId);
        AddExternalId(release, "trakt", First(attrs, "trakt") ?? First(attrs, "traktid"));
    }

    private static void AddExternalId(Release release, string source, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim().Trim('0').Length == 0)
        {
            return;
        }

        release.ExternalIds.Add(new ExternalId
        {
            Ordinal = release.ExternalIds.Count,
            Source = source,
            Value = raw.Trim(),
        });
    }

    private static string? BuildPropertiesJson(IReadOnlyDictionary<string, List<string>> attrs)
    {
        var dict = new Dictionary<string, object>();

        if (int.TryParse(First(attrs, "grabs"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var grabs))
        {
            dict["grabs"] = grabs;
        }

        if (int.TryParse(First(attrs, "files"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var files))
        {
            dict["files"] = files;
        }

        var usenetDate = First(attrs, "usenetdate");
        if (!string.IsNullOrWhiteSpace(usenetDate))
        {
            dict["usenetdate"] = usenetDate;
        }

        var poster = First(attrs, "poster");
        if (!string.IsNullOrWhiteSpace(poster))
        {
            dict["poster"] = poster;
        }

        var group = First(attrs, "group");
        if (!string.IsNullOrWhiteSpace(group))
        {
            dict["group"] = group;
        }

        if (int.TryParse(
            First(attrs, "comments"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var comments))
        {
            dict["comments"] = comments;
        }

        var password = First(attrs, "password");
        if (!string.IsNullOrWhiteSpace(password))
        {
            dict["password"] = password;
        }

        return dict.Count > 0 ? JsonSerializer.Serialize(dict) : null;
    }
}
