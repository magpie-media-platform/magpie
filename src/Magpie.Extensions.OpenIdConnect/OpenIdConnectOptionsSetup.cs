using System;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;

using Magpie.Sdk.Security;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Magpie.Extensions.OpenIdConnect;

internal sealed class OpenIdConnectOptionsSetup(
    IServiceScopeFactory scopeFactory,
    IDataProtectionProvider protector,
    IOptionsMonitorCache<OpenIdConnectOptions> optionsCache,
    IHttpClientFactory httpClientFactory,
    ILogger<OpenIdConnectOptionsSetup> logger) : IConfigureNamedOptions<OpenIdConnectOptions>
{
    private readonly ConditionalWeakTable<RemoteAuthenticationOptions, OpenIdConnectSettings> _settings = new();

    public OpenIdConnectSettings? GetSettings(RemoteAuthenticationOptions options)
    {
        return _settings.TryGetValue(options, out var settings) ? settings : null;
    }

    public void Invalidate()
    {
        optionsCache.TryRemove(Constants.SchemeName);
    }

    public void Configure(OpenIdConnectOptions options)
    {
        Configure(Options.DefaultName, options);
    }

    public void Configure(string? name, OpenIdConnectOptions options)
    {
        if (name != Constants.SchemeName)
        {
            return;
        }

        var settings = Load();
        if (settings is not null)
        {
            _settings.Add(options, settings);
        }

        options.CallbackPath = Constants.CallbackPath;
        options.RemoteSignOutPath = PathString.Empty;
        options.SignedOutCallbackPath = PathString.Empty;
        options.EventsType = typeof(SignInEvents);
        options.DataProtectionProvider = new MagpieDataProtector(protector, Constants.SchemeName);
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.UsePkce = true;
        options.MapInboundClaims = false;
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = true;
        options.Backchannel = httpClientFactory.CreateClient(Constants.SchemeName);

        if (settings is { Enabled: true, SecretProblem: { } problem })
        {
            logger.LogWarning("OpenID Connect sign-in is unavailable: {Problem}", problem);
        }

        if (settings?.IsUsable != true)
        {
            options.ClientId = Constants.ProviderType;
            options.Configuration = new OpenIdConnectConfiguration();
            return;
        }

        options.Authority = settings.Authority;
        options.ClientId = settings.ClientId;
        options.ClientSecret = settings.ClientSecret;
        options.Scope.Clear();
        foreach (var scope in settings.ScopeList())
        {
            options.Scope.Add(scope);
        }

        options.ClaimActions.MapUniqueJsonKey(settings.UsernameClaim, settings.UsernameClaim);
        if (settings.EmailClaim.Length > 0)
        {
            options.ClaimActions.MapUniqueJsonKey(settings.EmailClaim, settings.EmailClaim);
        }

        options.ClaimActions.MapJsonKey(settings.RoleClaim, settings.RoleClaim);
    }

    private OpenIdConnectSettings? Load()
    {
        try
        {
            using var scope = scopeFactory.CreateScope();

            return scope.ServiceProvider.GetRequiredService<SettingsReader>()
                .ReadAsync(CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OpenID Connect sign-in is unavailable because its settings did not load");
            return null;
        }
    }
}
