using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Enums;
using Magpie.Models.UI;
using Magpie.Sdk.UI;

namespace Magpie.Extensions.PlayablePosters;

internal sealed class GalleryPosterUiProvider : IUIExtensionProvider, IAssetProvider
{
    private static readonly Guid PosterUIExtensionId = new("B8380E36-EEF1-4390-AAE3-BD2903CF94F6");
    private static readonly Guid AssetId = new("6F8E9EFD-1F6B-4B3B-90B6-9A27E5B517B5");

    private const string AssetPath = "playable-poster.js";
    private const string ResourceName = "Magpie.Extensions.PlayablePosters.Assets.playable-poster.js";

    /// <inheritdoc />
    public IEnumerable<UIExtension> GetUIExtensions()
    {
        return
        [
            new()
            {
                Id = PosterUIExtensionId,
                ExtensionId = Constants.ExtensionId,
                Name = "Playable Poster",
                Slot = "content.gallery.poster",
                Modifier = nameof(UISlotModifier.Replace),
                TagName = "magpie-playable-poster",
                Priority = 100
            }
        ];
    }

    /// <inheritdoc />
    public IEnumerable<Asset> ListAssets()
    {
        return
        [
            new()
            {
                Id = AssetId,
                ExtensionId = Constants.ExtensionId,
                Name = "Playable poster component",
                Kind = AssetKind.Script,
                RelativePath = AssetPath,
                Priority = 100
            }
        ];
    }

    /// <inheritdoc />
    public Task<Stream?> GetAssetStreamAsync(string relativePath, CancellationToken cancellationToken = default) =>
        Task.FromResult(string.Equals(relativePath, AssetPath, StringComparison.Ordinal)
            ? typeof(GalleryPosterUiProvider).Assembly.GetManifestResourceStream(ResourceName)
            : null);
}
