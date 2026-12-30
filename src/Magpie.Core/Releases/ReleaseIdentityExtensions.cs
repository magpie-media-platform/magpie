using System;
using System.Collections.Generic;
using System.Linq;

using Magpie.Models.Data;

namespace Magpie.Core.Releases;

internal static class ReleaseIdentityExtensions
{
    internal static HashSet<(string Authority, string Value)> Normalize(this IEnumerable<ReleaseIdentityKey> keys)
    {
        return keys
            .Where(key => !string.IsNullOrWhiteSpace(key.Authority) && !string.IsNullOrWhiteSpace(key.Value))
            .Select(key => (key.Authority.Trim().ToLowerInvariant(), key.Value.Trim().ToLowerInvariant()))
            .ToHashSet();
    }

    internal static bool IsSameReleaseAs(this Release left, Release right)
    {
        var leftKeys = left.IdentityKeys.Normalize();
        var rightKeys = right.IdentityKeys.Normalize();
        return MatchImmutableKeys(leftKeys, rightKeys) ??
            (leftKeys.Overlaps(rightKeys) || SourceIdentities(left).Overlaps(SourceIdentities(right)));
    }

    internal static List<Release> FindSameReleases(this Release incoming, IEnumerable<Release> observations)
    {
        var candidates = observations.Where(candidate => incoming.IsSameReleaseAs(candidate)).ToList();
        if (candidates.Count < 2 || HasImmutableKeys(incoming))
        {
            return candidates;
        }

        var first = candidates.Find(HasImmutableKeys);
        if (first is null || !candidates.Any(candidate => first.HasConflictingIdentity(candidate)))
        {
            return candidates;
        }

        var sameUrl = candidates.Where(candidate => incoming.InfoUrl is not null &&
            (candidate.IndexerId == incoming.IndexerId && candidate.InfoUrl == incoming.InfoUrl ||
                candidate.Sources.Any(source => source.IndexerId == incoming.IndexerId &&
                    source.InfoUrl == incoming.InfoUrl))).ToList();
        return sameUrl.Count == 1
            ? sameUrl
            : [.. candidates.Where(candidate => !HasImmutableKeys(candidate))];
    }

    internal static bool HasConflictingIdentity(this Release left, Release right)
    {
        return MatchImmutableKeys(left.IdentityKeys.Normalize(), right.IdentityKeys.Normalize()) == false;
    }

    internal static bool IsDownloadOf(this Download download, Release release)
    {
        if (download.ReleaseId == release.Id)
        {
            return true;
        }

        var sameSource = release.IndexerId is not null && !string.IsNullOrWhiteSpace(release.ExternalId) &&
            download.Release?.IndexerId == release.IndexerId && download.Release.ExternalId == release.ExternalId;
        if (!sameSource && (release.IdentityKeys.Count == 0 || download.ReleaseIdentityKeys.Count == 0))
        {
            return false;
        }

        var releaseKeys = release.IdentityKeys.Normalize();
        var downloadKeys = download.ReleaseIdentityKeys.Normalize();
        if (sameSource && download.Release is { } stored)
        {
            downloadKeys.UnionWith(stored.IdentityKeys.Normalize());
        }

        return MatchImmutableKeys(releaseKeys, downloadKeys) ?? (sameSource || releaseKeys.Overlaps(downloadKeys));
    }

    private static bool HasImmutableKeys(Release release)
    {
        return ImmutableIdentityKeys(release.IdentityKeys.Normalize()).Count > 0;
    }

    private static bool? MatchImmutableKeys(
        HashSet<(string Authority, string Value)> left,
        HashSet<(string Authority, string Value)> right)
    {
        var leftImmutable = ImmutableIdentityKeys(left);
        var rightImmutable = ImmutableIdentityKeys(right);
        return leftImmutable.Count == 0 || rightImmutable.Count == 0
            ? null
            : leftImmutable.Overlaps(rightImmutable);
    }

    private static HashSet<(string Authority, string Value)> ImmutableIdentityKeys(
        HashSet<(string Authority, string Value)> keys)
    {
        return keys
            .Where(key => key.Authority != "fallback" &&
                !key.Authority.StartsWith("indexer:", StringComparison.Ordinal))
            .ToHashSet();
    }

    private static HashSet<(Guid IndexerId, string? ExternalId, Uri? InfoUrl)> SourceIdentities(Release release)
    {
        var identities = new HashSet<(Guid IndexerId, string? ExternalId, Uri? InfoUrl)>();
        foreach (var source in release.Sources)
        {
            AddSourceIdentity(identities, source.IndexerId, source.ExternalId, source.InfoUrl);
        }

        AddSourceIdentity(identities, release.IndexerId, release.ExternalId, release.InfoUrl);
        return identities;
    }

    private static void AddSourceIdentity(
        HashSet<(Guid IndexerId, string? ExternalId, Uri? InfoUrl)> identities,
        Guid? indexerId,
        string? externalId,
        Uri? infoUrl)
    {
        if (indexerId is not { } value)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(externalId))
        {
            identities.Add((value, externalId, null));
        }
        else if (infoUrl is not null)
        {
            identities.Add((value, null, infoUrl));
        }
    }
}
