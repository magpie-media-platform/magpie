using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Plex.Models;

namespace Magpie.Extensions.Plex;

internal interface IPlexClient
{
    Task<PlexServerIdentity> GetIdentityAsync(PlexSettings settings, CancellationToken cancellationToken);

    Task<bool> RefreshAllLibrariesAsync(PlexSettings settings, CancellationToken cancellationToken);

    Task<bool> RefreshLibraryAsync(
        PlexSettings settings,
        string sectionKey,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<PlexSection>> GetSectionsAsync(
        PlexSettings settings,
        CancellationToken cancellationToken);

    Task<string?> TryFindItemIdByExternalIdsAsync(
        PlexSettings settings,
        IReadOnlyDictionary<string, string> externalIds,
        string contentType,
        string? title,
        string? parentLibraryId,
        CancellationToken cancellationToken);
}
