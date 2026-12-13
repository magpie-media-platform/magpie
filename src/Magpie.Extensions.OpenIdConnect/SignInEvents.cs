using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.OpenIdConnect;

internal sealed class SignInEvents(
    OpenIdConnectOptionsSetup optionsSetup,
    SettingsReader settingsReader,
    AccountSignIn accountSignIn,
    ILogger<SignInEvents> logger) : OpenIdConnectEvents
{
    private static KeyValuePair<string, string?>[] Failed => [new("externalSignIn", "failed")];

    public override async Task MessageReceived(MessageReceivedContext context)
    {
        if (context.Properties?.Items.ContainsKey(Constants.SettingsFingerprintItem) != true)
        {
            context.Fail("The sign-in state is missing, expired, or not from this Magpie installation.");
            return;
        }

        var settings = await ReadChallengeSettingsAsync(
            context.Options,
            context.Properties,
            context.HttpContext.RequestAborted).ConfigureAwait(false);
        if (settings is null)
        {
            context.Fail("The OpenID Connect settings changed during sign-in.");
        }
    }

    public override async Task TicketReceived(TicketReceivedContext context)
    {
        var cancellationToken = context.HttpContext.RequestAborted;
        bool signedIn;

        try
        {
            var settings = await ReadChallengeSettingsAsync(context.Options, context.Properties, cancellationToken)
                .ConfigureAwait(false);
            signedIn = settings is not null && context.Principal is not null && await accountSignIn
                .SignInAsync(context.HttpContext, context.Principal, settings, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "OpenID Connect sign-in could not prepare the Magpie account");
            signedIn = false;
        }

        string? returnUrl = null;
        context.Properties?.Items.TryGetValue(Constants.ReturnUrlItem, out returnUrl);
        Complete(context, signedIn ? [new("externalSignIn", "complete"), new("returnUrl", returnUrl ?? "/")] : Failed);
    }

    public override Task RemoteFailure(RemoteFailureContext context)
    {
        if (context.Failure is OperationCanceledException canceled &&
            context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            ExceptionDispatchInfo.Throw(canceled);
        }

        logger.LogWarning("OpenID Connect sign-in failed: {Reason}", context.Failure?.Message);
        Complete(context, Failed);
        return Task.CompletedTask;
    }

    private static void Complete(
        HandleRequestContext<RemoteAuthenticationOptions> context,
        KeyValuePair<string, string?>[] query)
    {
        context.Response.Redirect(context.Request.PathBase + "/login" + QueryString.Create(query));
        context.HandleResponse();
    }

    private async Task<OpenIdConnectSettings?> ReadChallengeSettingsAsync(
        RemoteAuthenticationOptions options,
        AuthenticationProperties? properties,
        CancellationToken cancellationToken)
    {
        var settings = await settingsReader.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!settings.IsUsable || settings != optionsSetup.GetSettings(options))
        {
            optionsSetup.Invalidate();
            return null;
        }

        return properties?.Items.TryGetValue(Constants.SettingsFingerprintItem, out var fingerprint) == true &&
            fingerprint == settings.Fingerprint() ? settings : null;
    }
}
