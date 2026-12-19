using System;
using System.Linq;
using System.Net.Http;

using Magpie.Sdk.Api;
using Magpie.Sdk.Diagnostics;
using Magpie.Sdk.Extensions;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.UI;

using Microsoft.Extensions.DependencyInjection;

namespace Magpie.Extensions.Emby;

/// <summary>
/// The Magpie extension for Emby media servers.
/// </summary>
public sealed class EmbyExtension : IExtension
{
    /// <inheritdoc />
    public Guid Id => Constants.ExtensionId;

    /// <inheritdoc />
    public string Name => Constants.DisplayName;

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpClient<IEmbyClient, EmbyClient>()
            .AddUpstreamCooldown(request =>
                request.Headers.TryGetValues("X-Emby-Token", out var vals) ? vals.FirstOrDefault() : null)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });

        services.AddScoped<IMediaServerIntegration, EmbyMediaServerIntegration>();
        services.AddScoped<EmbyLibraryService>();

        services.AddScoped<IDiagnosticCheck, EmbyLibraryMappingDiagnostic>();

        services.AddSingleton<IApiEndpointGroup, EmbyLibrariesEndpointGroup>();

        services.AddSingleton<IAssetProvider, EmbyAssetProvider>();
    }
}
