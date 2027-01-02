using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions.Repositories;
using Magpie.Api;
using Magpie.Core;
using Magpie.Models.Arguments;
using Magpie.Models.Bulk;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Filtering;
using Magpie.Sdk.Api;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core.Content;

[TestFixture]
public sealed class ContentBulkEndpointTests
{
    private const string Filter = "ParentId null and (Relationships !has (Kind = \"director\"))";

    private Mock<IContentService> _content = null!;
    private List<BulkAction<ContentFilterCriteria>> _actions = null!;
    private List<BulkPatch<ContentFilterCriteria, ContentHierarchyItemPatch>> _patches = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    [SetUp]
    public async Task SetUp()
    {
        _actions = [];
        _patches = [];
        _content = new Mock<IContentService>();
        _content.Setup(service => service.BulkPatchAsync(
                Capture.In(_patches), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkResult { Count = 1 });
        _content.Setup(service => service.BulkDeleteAsync(
                Capture.In(_actions), It.IsAny<bool>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkResult { Count = 1 });
        _content.Setup(service => service.PreviewBulkDeleteAsync(
                Capture.In(_actions), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        new MagpieCoreApiExtension().RegisterServices(builder.Services);
        builder.Services.AddSingleton(_content.Object);
        builder.Services.AddSingleton<IFilterService>(new FilterService(
            Mock.Of<IContentFilterRepository>(), Mock.Of<ISubjectFilterRepository>()));
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(nameof(Role.Viewer), policy => policy.RequireAuthenticatedUser());
            options.AddPolicy(nameof(Role.Manager), policy => policy.RequireAuthenticatedUser());
        });
        _app = builder.Build();
        _app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test"));
            return next(context);
        });
        _app.UseAuthorization();
        _app.Services.GetServices<IApiEndpointGroup>().Single(group => group.Name == "content")
            .MapEndpoints(_app.MapGroup("/content"));
        await _app.StartAsync().ConfigureAwait(false);
        _client = _app.GetTestClient();
    }

    [TearDown]
    public async Task TearDown()
    {
        _client.Dispose();
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    [TestCase(true, true)]
    [TestCase(false, null)]
    public async Task BulkPatch_ScopesTheFilterToTopLevelItems_WhenTopLevelOnlyIsSet(
        bool topLevelOnly,
        bool? expected)
    {
        // Arrange
        var request = new { filter = Filter, topLevelOnly, patch = new { } };

        // Act
        using var response = await _client.PatchAsJsonAsync("/content/bulk", request).ConfigureAwait(false);

        // Assert
        response.EnsureSuccessStatusCode();
        var criteria = _patches.Single().Filter!.ContentHierarchyItem.And.ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(criteria, Is.Not.Empty);
            Assert.That(criteria.Select(item => item.RootLevelOnly), Is.All.EqualTo(expected));
        }
    }

    [TestCase("/content/bulk/delete", true, true)]
    [TestCase("/content/bulk/delete", false, null)]
    [TestCase("/content/bulk/delete-preview", true, true)]
    [TestCase("/content/bulk/delete-preview", false, null)]
    public async Task BulkDelete_ScopesTheFilterToTopLevelItems_WhenTopLevelOnlyIsSet(
        string path,
        bool topLevelOnly,
        bool? expected)
    {
        // Arrange
        var request = new { filter = Filter, topLevelOnly };

        // Act
        using var response = await _client.PostAsJsonAsync(path, request).ConfigureAwait(false);

        // Assert
        response.EnsureSuccessStatusCode();
        var criteria = _actions.Single().Filter!.ContentHierarchyItem.And.ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(criteria, Is.Not.Empty);
            Assert.That(criteria.Select(item => item.RootLevelOnly), Is.All.EqualTo(expected));
        }
    }

    [TestCase(null)]
    [TestCase(" ")]
    public async Task BulkDelete_SelectsNothing_WhenTopLevelOnlyIsSetWithoutAFilter(string? filter)
    {
        // Arrange
        var request = new { filter, topLevelOnly = true };

        // Act
        using var response = await _client.PostAsJsonAsync("/content/bulk/delete", request).ConfigureAwait(false);

        // Assert
        response.EnsureSuccessStatusCode();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_actions.Single().Filter, Is.Null);
            Assert.That(_actions.Single().Ids, Is.Null);
        }
    }
}
