using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models;

namespace Magpie.Sdk.Content;

/// <summary>
/// A metadata provider that can find the parents of an item.
/// </summary>
public interface IContentHierarchyMetadataPathProvider : IContentHierarchyMetadataProvider
{
    /// <summary>
    /// Gets the item and its parents. Each entry has an initial contribution.
    /// </summary>
    /// <param name="contentType">The content type slug</param>
    /// <param name="level">The level slug of the item</param>
    /// <param name="externalIdKey">The external id source</param>
    /// <param name="externalId">The external id value</param>
    /// <param name="cancellationToken">The token that cancels the operation</param>
    /// <returns>The path from the root to the item, or an empty list when the provider cannot find it</returns>
    Task<IReadOnlyList<ChildHierarchyDefinition>> GetHierarchyPathAsync(
        string contentType,
        string level,
        string externalIdKey,
        string externalId,
        CancellationToken cancellationToken = default);
}
