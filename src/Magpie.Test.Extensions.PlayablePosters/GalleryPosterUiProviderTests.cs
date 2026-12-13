using System.Linq;
using System.Threading.Tasks;

using Magpie.Extensions.PlayablePosters;
using Magpie.Models.Enums;
using Magpie.Sdk.Extensions;

using NUnit.Framework;

namespace Magpie.Test.Extensions.PlayablePosters;

[TestFixture]
internal sealed class GalleryPosterUiProviderTests
{
    [Test]
    public void GetUIExtensions_ReplacesTheGalleryPosterSlot_WhenTheProviderIsAsked()
    {
        // Arrange
        var provider = new GalleryPosterUiProvider();

        // Act
        var extension = provider.GetUIExtensions().Single();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(extension.ExtensionId, Is.EqualTo(new PlayablePostersExtension().Id));
            Assert.That(extension.Slot, Is.EqualTo("content.gallery.poster"));
            Assert.That(extension.Modifier, Is.EqualTo("Replace"));
            Assert.That(extension.TagName, Is.EqualTo("magpie-playable-poster"));
        }
    }

    [Test]
    public async Task ListAssets_DeclaresTheScriptTheProviderServes_WhenTheAssetsAreListed()
    {
        // Arrange
        var provider = new GalleryPosterUiProvider();

        // Act
        var asset = provider.ListAssets().Single();
        using var stream = await provider.GetAssetStreamAsync(asset.RelativePath!).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asset.RelativePath, Is.EqualTo("playable-poster.js"));
            Assert.That(asset.Kind, Is.EqualTo(AssetKind.Script));
            Assert.That(stream?.Length, Is.Positive);
        }
    }

    [Test]
    public async Task GetAssetStreamAsync_ReturnsNull_WhenThePathIsUnknown()
    {
        // Arrange
        var provider = new GalleryPosterUiProvider();

        // Act
        using var stream = await provider.GetAssetStreamAsync("missing.js").ConfigureAwait(false);

        // Assert
        Assert.That(stream, Is.Null);
    }

    [Test]
    public void TargetABI_ReturnsNull_WhenTheExtensionIsCreated()
    {
        // Arrange
        IExtension extension = new PlayablePostersExtension();

        // Act
        var targetAbi = extension.TargetABI;

        // Assert
        Assert.That(targetAbi, Is.Null);
    }
}
