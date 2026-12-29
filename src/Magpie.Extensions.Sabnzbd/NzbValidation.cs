using System;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;

using Magpie.Models;

namespace Magpie.Extensions.Sabnzbd;

internal static class NzbValidation
{
    public static void ValidateNzbPayload(byte[] bytes, string? contentType)
    {
        if (bytes is null || bytes.Length == 0)
        {
            throw new ReleasePayloadRejectedException(
                "The indexer returned an empty response instead of an .nzb file.");
        }

        var preview = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 512))
            .TrimStart('\uFEFF', ' ', '\t', '\r', '\n');

        if (contentType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true ||
            preview.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            preview.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase))
        {
            throw new ReleasePayloadRejectedException(
                "The indexer returned an HTML page instead of an .nzb file.",
                IsTemporaryError(preview));
        }

        if (preview.StartsWith("{", StringComparison.Ordinal))
        {
            throw new ReleasePayloadRejectedException(
                "The indexer returned a JSON response instead of an .nzb file.",
                IsTemporaryError(preview));
        }

        XDocument document;
        try
        {
            using var stream = new MemoryStream(bytes);
            document = XDocument.Load(stream);
        }
        catch (Exception ex) when (ex is XmlException or FormatException)
        {
            throw new ReleasePayloadRejectedException(
                "The indexer returned a file that is not a valid .nzb file.");
        }

        var root = document.Root;
        if (root is null)
        {
            throw new ReleasePayloadRejectedException(
                "The indexer returned an empty XML document instead of an .nzb file.");
        }

        if (string.Equals(root.Name.LocalName, "error", StringComparison.OrdinalIgnoreCase))
        {
            var code = root.Attribute("code")?.Value;
            var description = code switch
            {
                "100" or "101" or "102" or "103" => "Incorrect user credentials",
                "910" => "The indexer API is disabled.",
                "429" or "500" or "501" => "Request limit reached",
                _ => "The indexer did not return an NZB file.",
            };

            var isTransient = code is "100" or "101" or "102" or "103" or "408" or "429" or "500" or "501" or
                "900" or "910";

            throw new ReleasePayloadRejectedException(description, isTransient);
        }

        if (!string.Equals(root.Name.LocalName, "nzb", StringComparison.OrdinalIgnoreCase))
        {
            throw new ReleasePayloadRejectedException(
                "The indexer returned an XML document that is not an .nzb file.");
        }
    }

    internal static bool IsTemporaryError(string preview)
    {
        return preview.Contains("request limit", StringComparison.OrdinalIgnoreCase) ||
        preview.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
        preview.Contains("too many requests", StringComparison.OrdinalIgnoreCase) ||
        preview.Contains("temporarily unavailable", StringComparison.OrdinalIgnoreCase) ||
        preview.Contains("service unavailable", StringComparison.OrdinalIgnoreCase) ||
        preview.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
        preview.Contains("forbidden", StringComparison.OrdinalIgnoreCase) ||
        preview.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
        preview.Contains("invalid api key", StringComparison.OrdinalIgnoreCase);
    }
}
