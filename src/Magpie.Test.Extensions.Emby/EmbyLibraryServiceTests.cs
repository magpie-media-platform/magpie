using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Emby;
using Magpie.Models;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Emby;

[TestFixture]
public sealed class EmbyLibraryServiceTests
{
    private readonly Guid _id = Guid.NewGuid();
    private Mock<IEmbyClient> _client = null!;
    private EmbyLibraryService _subject = null!;

    [SetUp]
    public void SetUp()
    {
        var servers = new Mock<IMediaServerService>();
        servers.Setup(service => service.ResolveSettingsAsync(
                _id,
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>
            {
                ["host"] = "https://old.example",
                ["apiKey"] = "saved"
            });
        _client = new Mock<IEmbyClient>();
        _client.Setup(client => client.GetVirtualFoldersAsync(
                It.IsAny<EmbySettings>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _subject = new EmbyLibraryService(
            servers.Object,
            _client.Object,
            NullLogger<EmbyLibraryService>.Instance);
    }

    [TestCase("https://new.example", "fresh", "new.example", "fresh")]
    [TestCase("https://old.example", "", "old.example", "saved")]
    public async Task ListLibrariesAsync_UsesMatchingCredential_WhenEditingServer(
        string url,
        string credential,
        string expectedHost,
        string expectedCredential)
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["host"] = url, ["apiKey"] = credential };

        // Act
        await _subject.ListLibrariesAsync(_id, settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        _client.Verify(client => client.GetVirtualFoldersAsync(
            It.Is<EmbySettings>(value => value.Host.Host == expectedHost && value.ApiKey == expectedCredential),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task ListLibrariesAsync_RejectsReplacementCredential_WhenHostIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["apiKey"] = "replacement" };

        // Act
        var result = await _subject.ListLibrariesAsync(_id, settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Fatal));
            _client.VerifyNoOtherCalls();
        }
    }

    [Test]
    public async Task ListLibrariesAsync_RejectsSavedCredential_WhenHostChanges()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["host"] = "https://new.example" };

        // Act
        var result = await _subject.ListLibrariesAsync(_id, settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Fatal));
            _client.VerifyNoOtherCalls();
        }
    }

    [Test]
    public async Task ListEmbyLibrariesAsync_ReturnsUnprocessableEntity_WhenProviderRejectsCredentials()
    {
        // Arrange
        _client.Setup(client => client.GetVirtualFoldersAsync(
                It.IsAny<EmbySettings>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new EmbyAuthenticationException("Rejected"));
        var group = new EmbyLibrariesEndpointGroup();
        var request = new EmbyLibrariesRequest { MediaServerId = _id };

        // Act
        var result = await group
            .ListEmbyLibrariesAsync(_subject, request, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(((IStatusCodeHttpResult)result).StatusCode, Is.EqualTo(422));
    }
}
