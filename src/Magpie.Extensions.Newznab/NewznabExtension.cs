using System;
using System.Net.Http;

using Magpie.Sdk.Extensions;
using Magpie.Sdk.Http;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Releases;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Newznab;

/// <summary>
/// The Magpie extension for Newznab indexers.
/// </summary>
public sealed class NewznabExtension : IExtension
{
    private static readonly Guid ExtensionId = new("67B82EE8-F465-4B9B-8FE0-7D6D3A0A2B4C");

    /// <inheritdoc />
    public Guid Id => ExtensionId;

    /// <inheritdoc />
    public string Name => Constants.DisplayName;

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        services.AddHttpClient<INewznabClient, NewznabClient>()
            .ConfigureHttpClient((provider, client) =>
            {
                client.Timeout = provider.GetRequiredService<HttpOptions>().Timeout;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Magpie");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            })
            .RemoveAllLoggers();

        services.AddSingleton<IReleaseComparer, NewznabReleaseComparer>();

        foreach (var preset in NewznabPresets.All)
        {
            services.AddScoped<IIndexerIntegration>(sp => new NewznabIndexerIntegration(
                preset,
                sp.GetRequiredService<INewznabClient>(),
                sp.GetRequiredService<ILogger<NewznabIndexerIntegration>>()));
        }
    }
}
