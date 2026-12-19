using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Enums;
using Magpie.Models.UI;
using Magpie.Sdk.UI;

namespace Magpie.Extensions.Emby;

internal sealed class EmbyAssetProvider : IAssetProvider
{
    private static readonly Guid AssetId = new("A0C233A2-496A-4145-A203-4559CE23A34C");
    private const string AssetPath = "emby-libraries.js";
    private const string ResourceName = "Magpie.Extensions.Emby.Assets.emby-libraries.js";

    public IEnumerable<Asset> ListAssets()
    {
        return
        [
            new Asset
            {
                Id = AssetId,
                ExtensionId = Constants.ExtensionId,
                Name = "Emby library options",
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

        var stream = typeof(EmbyAssetProvider).Assembly.GetManifestResourceStream(ResourceName);
        return Task.FromResult(stream);
    }
}
