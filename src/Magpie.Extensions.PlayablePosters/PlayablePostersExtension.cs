using System;

using Magpie.Sdk.Extensions;
using Magpie.Sdk.UI;

using Microsoft.Extensions.DependencyInjection;

namespace Magpie.Extensions.PlayablePosters;

/// <summary>
/// The Magpie extension that plays a preview clip in the gallery poster.
/// </summary>
public sealed class PlayablePostersExtension : IExtension
{
    /// <inheritdoc />
    public Guid Id { get; } = Constants.ExtensionId;

    /// <inheritdoc />
    public string Name => "Playable Posters";

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        services.AddSingleton<GalleryPosterUiProvider>();
        services.AddSingleton<IUIExtensionProvider>(provider => provider.GetRequiredService<GalleryPosterUiProvider>());
        services.AddSingleton<IAssetProvider>(provider => provider.GetRequiredService<GalleryPosterUiProvider>());
    }
}
