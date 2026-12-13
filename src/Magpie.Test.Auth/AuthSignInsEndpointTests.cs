using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Api;
using Magpie.Sdk.Api;
using Magpie.Sdk.Auth;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Auth;

[TestFixture]
public sealed class AuthSignInsEndpointTests
{
    private ServiceProvider _services = null!;
    private RequestDelegate _pipeline = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var listed = new Mock<IExternalSignInProvider>();
        listed.Setup(provider => provider.ListSignInsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ExternalSignIn { Name = "Authelia", Path = "/api/oidc/login" },
            new ExternalSignIn { Name = "Other site", Path = "//evil.example/login" },
            new ExternalSignIn { Name = "Backslash", Path = "/\\evil.example/login" },
            new ExternalSignIn { Name = "Absolute", Path = "https://evil.example/login" },
            new ExternalSignIn { Name = "Tab", Path = "/\t/evil.example/login" },
            new ExternalSignIn { Name = "Line break", Path = "/\n/evil.example/login" },
            new ExternalSignIn { Name = " ", Path = "/api/unnamed" }
        ]);
        var nullList = new Mock<IExternalSignInProvider>();
        nullList.Setup(provider => provider.ListSignInsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<ExternalSignIn>)null!);
        var nullEntry = new Mock<IExternalSignInProvider>();
        nullEntry.Setup(provider => provider.ListSignInsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([null!, new ExternalSignIn { Name = "Second", Path = "/api/second/login" }]);
        var failing = new Mock<IExternalSignInProvider>();
        failing.Setup(provider => provider.ListSignInsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider unavailable"));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new DiagnosticListener("Magpie.Test.Auth"));
        services.AddRouting();
        services.AddMagpieAuth(new ConfigurationBuilder().Build());
        services.AddMagpieAuthenticationScheme();
        services.AddSingleton(Mock.Of<ITokenService>());
        services.AddSingleton(Mock.Of<IApiKeyService>());
        services.AddSingleton(Mock.Of<IUserService>());
        services.AddSingleton(failing.Object);
        services.AddSingleton(nullList.Object);
        services.AddSingleton(listed.Object);
        services.AddSingleton(nullEntry.Object);
        new MagpieCoreApiExtension().RegisterServices(services);
        _services = services.BuildServiceProvider();

        var app = new ApplicationBuilder(_services);
        app.UseRouting();
        app.UseAuthorization();
        app.UseEndpoints(endpoints => _services
            .GetServices<IApiEndpointGroup>()
            .Single(group => group.Name == "auth")
            .MapEndpoints(endpoints.MapGroup("/api/auth")));
        _pipeline = app.Build();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        await _services.DisposeAsync().ConfigureAwait(false);
    }

    [Test]
    public async Task ListSignInsAsync_ReturnsValidEntriesFromEveryProvider_WhenCallerIsAnonymous()
    {
        // Arrange
        using var body = new MemoryStream();
        var httpContext = new DefaultHttpContext { RequestServices = _services };
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.Path = "/api/auth/sign-ins";
        httpContext.Response.Body = body;

        // Act
        await _pipeline(httpContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(httpContext.Response.StatusCode, Is.EqualTo(200));
            Assert.That(
                Encoding.UTF8.GetString(body.ToArray()),
                Is.EqualTo(
                    "[{\"name\":\"Authelia\",\"path\":\"/api/oidc/login\"}," +
                    "{\"name\":\"Second\",\"path\":\"/api/second/login\"}]"));
        }
    }
}
