using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Enums;
using Magpie.Models.UI;
using Magpie.Sdk.UI;

namespace Magpie.Extensions.Plex;

internal sealed class PlexAssetProvider : IAssetProvider
{
    private static readonly Guid AssetId = new("936A65B6-1264-4563-9290-26944D185839");
    private const string AssetPath = "plex-libraries.js";
    private const string ResourceName = "Magpie.Extensions.Plex.Assets.plex-libraries.js";

    public IEnumerable<Asset> ListAssets()
    {
        return
        [
            new Asset
            {
                Id = AssetId,
                ExtensionId = Constants.ExtensionId,
                Name = "Plex library options",
                Kind = AssetKind.Script,
                RelativePath = AssetPath,
                Priority = 100
            }
        ];
    }

    public Task<Stream?> GetAssetStreamAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(relativePath, AssetPath, StringComparison.Ordinal))
        {
            return Task.FromResult<Stream?>(null);
        }

        var stream = typeof(PlexAssetProvider).Assembly.GetManifestResourceStream(ResourceName);
        return Task.FromResult(stream);
    }
}
