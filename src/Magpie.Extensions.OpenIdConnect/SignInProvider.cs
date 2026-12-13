using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Sdk.Auth;

using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;

namespace Magpie.Extensions.OpenIdConnect;

internal sealed class SignInProvider(
    SettingsReader settingsReader,
    IOptionsMonitor<OpenIdConnectOptions> options,
    OpenIdConnectOptionsSetup optionsSetup) : IExternalSignInProvider
{
    public async Task<IReadOnlyList<ExternalSignIn>> ListSignInsAsync(CancellationToken cancellationToken = default)
    {
        var settings = await settingsReader.ReadAsync(cancellationToken).ConfigureAwait(false);

        if (settings != optionsSetup.GetSettings(options.Get(Constants.SchemeName)))
        {
            optionsSetup.Invalidate();
        }

        return settings.IsUsable
            ? [new ExternalSignIn { Name = settings.DisplayName, Path = Constants.LoginPath }]
            : [];
    }
}
