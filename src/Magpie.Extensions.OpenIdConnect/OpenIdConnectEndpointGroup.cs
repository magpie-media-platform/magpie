using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Arguments;
using Magpie.Sdk.Api;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.OpenIdConnect;

internal sealed class OpenIdConnectEndpointGroup : IApiEndpointGroup
{
    private const string RefreshedQueryKey = "refreshed";

    public string Name => Constants.EndpointGroupName;

    public void MapEndpoints(IEndpointRouteBuilder builder)
    {
        builder.MapGet("login", LoginAsync).AllowAnonymous();
        builder.MapPatch("settings", SaveSettingsAsync).RequireAdmin();
    }

    internal static async Task<IResult> LoginAsync(
        HttpContext context,
        [FromServices] SettingsReader settingsReader,
        [FromServices] OpenIdConnectOptionsSetup optionsSetup,
        [FromServices] IAuthenticationHandlerProvider handlers,
        [FromServices] ILogger<OpenIdConnectEndpointGroup> logger,
        [FromQuery] string? returnUrl,
        CancellationToken cancellationToken)
    {
        var request = context.Request;
        var failed = Results.Redirect(request.PathBase + "/login" + QueryString.Create("externalSignIn", "failed"));
        try
        {
            var settings = await settingsReader.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!settings.IsUsable)
            {
                return failed;
            }

            var handler = await handlers.GetHandlerAsync(context, Constants.SchemeName).ConfigureAwait(false);
            if (handler is not OpenIdConnectHandler oidc || settings != optionsSetup.GetSettings(oidc.Options))
            {
                optionsSetup.Invalidate();
                return request.Query.ContainsKey(RefreshedQueryKey)
                    ? failed
                    : Results.Redirect(
                        request.PathBase + request.Path + request.QueryString.Add(RefreshedQueryKey, "1"));
            }

            var properties = new AuthenticationProperties { RedirectUri = "/" };
            properties.Items[Constants.SettingsFingerprintItem] = settings.Fingerprint();
            properties.Items[Constants.ReturnUrlItem] = IsLocalPath(returnUrl) ? returnUrl : "/";

            await context.ChallengeAsync(Constants.SchemeName, properties).ConfigureAwait(false);
            return Results.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "OpenID Connect sign-in could not start");
            if (!context.Response.HasStarted)
            {
                context.Response.Clear();
            }

            return failed;
        }
    }

    internal static async Task<IResult> SaveSettingsAsync(
        [FromServices] ISettingsService settings,
        [FromServices] OpenIdConnectOptionsSetup optionsSetup,
        [FromBody] SettingsGroupPatch patch,
        AuthenticatedUser user,
        CancellationToken cancellationToken)
    {
        await settings
            .PatchExtensionGroupAsync(Constants.ExtensionId, Constants.GroupName, patch, user.Id, cancellationToken)
            .ConfigureAwait(false);
        optionsSetup.Invalidate();
        return Results.NoContent();
    }

    private static bool IsLocalPath([NotNullWhen(true)] string? path)
    {
        return path is ['/', ..] && (path.Length == 1 || path[1] is not ('/' or '\\')) && !path.Any(char.IsControl);
    }
}
