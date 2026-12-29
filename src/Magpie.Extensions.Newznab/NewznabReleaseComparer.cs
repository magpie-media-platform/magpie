using System;
using System.Globalization;
using System.Text.Json;

using Magpie.Models.Data;
using Magpie.Sdk.Releases;

namespace Magpie.Extensions.Newznab;

internal sealed class NewznabReleaseComparer : IReleaseComparer
{
    public bool CanCompare(Release release)
    {
        if (release is null)
        {
            throw new ArgumentNullException(nameof(release));
        }

        return ParseGrabs(release) is not null;
    }

    public int Compare(Release left, Release right)
    {
        if (left is null)
        {
            throw new ArgumentNullException(nameof(left));
        }

        if (right is null)
        {
            throw new ArgumentNullException(nameof(right));
        }

        var leftGrabs = ParseGrabs(left);
        var rightGrabs = ParseGrabs(right);

        if (leftGrabs is not { } lg || rightGrabs is not { } rg)
        {
            return 0;
        }

        return rg.CompareTo(lg);
    }

    private static int? ParseGrabs(Release release)
    {
        if (!string.Equals(release.Protocol, Constants.UsenetProtocol, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(release.Properties))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(release.Properties);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("grabs", out var element))
            {
                return null;
            }

            return element.ValueKind switch
            {
                JsonValueKind.Number when element.TryGetInt32(out var value) && value >= 0 => value,
                JsonValueKind.String when int.TryParse(
                    element.GetString(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var value) && value >= 0 => value,
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
