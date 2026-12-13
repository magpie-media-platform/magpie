using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Arguments;
using Magpie.Sdk.Api;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Magpie.Extensions.Ldap;

internal sealed class LdapSettingsEndpointGroup : IApiEndpointGroup
{
    public string Name => "ldap";

    public void MapEndpoints(IEndpointRouteBuilder builder)
    {
        builder.MapPatch("settings", SaveAsync).RequireAdmin();
    }

    internal static async Task<IResult> SaveAsync(
        [FromServices] ISettingsService settings,
        [FromBody] SettingsGroupPatch patch,
        AuthenticatedUser user,
        CancellationToken cancellationToken)
    {
        await settings.PatchExtensionGroupAsync(
            LdapExtension.ExtensionId,
            LdapExtension.GroupName,
            patch,
            user.Id,
            cancellationToken).ConfigureAwait(false);
        var problem = await LdapSettings.FindSavedProblemAsync(settings, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new LdapSaveResult(problem));
    }
}
