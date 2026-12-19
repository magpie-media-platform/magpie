using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Emby.Models;

namespace Magpie.Extensions.Emby;

internal interface IEmbyClient
{
    Task<SystemInfo> GetSystemInfoAsync(EmbySettings settings, CancellationToken cancellationToken);

    Task<bool> RefreshAllLibrariesAsync(EmbySettings settings, CancellationToken cancellationToken);

    Task<bool> RefreshLibraryAsync(
        EmbySettings settings,
        string folderId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<VirtualFolder>> GetVirtualFoldersAsync(
        EmbySettings settings,
        CancellationToken cancellationToken);

    Task<string?> TryFindItemIdByExternalIdsAsync(
        EmbySettings settings,
        IReadOnlyDictionary<string, string> externalIds,
        string contentType,
        string? title,
        string? parentLibraryId,
        CancellationToken cancellationToken);
}
