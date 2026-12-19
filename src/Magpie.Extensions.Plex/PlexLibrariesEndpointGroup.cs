using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models;
using Magpie.Sdk.Api;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Magpie.Extensions.Plex;

internal sealed class PlexLibrariesEndpointGroup : IApiEndpointGroup
{
    public string Name => Constants.ProviderTypeName;

    public void MapEndpoints(IEndpointRouteBuilder builder)
    {
        builder.MapPost("libraries", ListPlexLibrariesAsync)
            .WithName(nameof(ListPlexLibrariesAsync))
            .Produces<IReadOnlyList<SettingSchemaOption>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .RequireManager();
    }

    internal async Task<IResult> ListPlexLibrariesAsync(
        [FromServices] PlexLibraryService libraryService,
        [FromBody] PlexLibrariesRequest request,
        CancellationToken cancellationToken)
    {
        var result = await libraryService
            .ListLibrariesAsync(request.MediaServerId, request.Settings, cancellationToken)
            .ConfigureAwait(false);

        return result.FailureKind switch
        {
            ConfigurationFailureKind.None => Results.Ok(result.Options),
            ConfigurationFailureKind.Fatal => Results.Problem(statusCode: StatusCodes.Status400BadRequest),
            ConfigurationFailureKind.Auth => Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity),
            _ => Results.Problem(statusCode: StatusCodes.Status502BadGateway)
        };
    }
}
