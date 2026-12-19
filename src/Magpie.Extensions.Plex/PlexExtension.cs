using System;
using System.Linq;
using System.Net.Http;

using Magpie.Sdk.Api;
using Magpie.Sdk.Diagnostics;
using Magpie.Sdk.Extensions;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.UI;

using Microsoft.Extensions.DependencyInjection;

namespace Magpie.Extensions.Plex;

/// <summary>
/// The Magpie extension for Plex media servers.
/// </summary>
public sealed class PlexExtension : IExtension
{
    /// <inheritdoc />
    public Guid Id => Constants.ExtensionId;

    /// <inheritdoc />
    public string Name => Constants.DisplayName;

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpClient<IPlexClient, PlexClient>()
            .AddUpstreamCooldown(request =>
                request.Headers.TryGetValues("X-Plex-Token", out var vals) ? vals.FirstOrDefault() : null)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });

        services.AddScoped<IMediaServerIntegration, PlexMediaServerIntegration>();
        services.AddScoped<PlexLibraryService>();

        services.AddScoped<IDiagnosticCheck, PlexLibraryMappingDiagnostic>();

        services.AddSingleton<IApiEndpointGroup, PlexLibrariesEndpointGroup>();

        services.AddSingleton<IAssetProvider, PlexAssetProvider>();
    }
}
