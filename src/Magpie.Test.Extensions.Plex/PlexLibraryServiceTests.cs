using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Plex;
using Magpie.Models;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Plex;

[TestFixture]
public sealed class PlexLibraryServiceTests
{
    private readonly Guid _id = Guid.NewGuid();
    private Mock<IPlexClient> _client = null!;
    private PlexLibraryService _subject = null!;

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
                ["token"] = "saved"
            });
        _client = new Mock<IPlexClient>();
        _client.Setup(client => client.GetSectionsAsync(
                It.IsAny<PlexSettings>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _subject = new PlexLibraryService(
            servers.Object,
            _client.Object,
            NullLogger<PlexLibraryService>.Instance);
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
        var settings = new Dictionary<string, string> { ["host"] = url, ["token"] = credential };

        // Act
        await _subject.ListLibrariesAsync(_id, settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        _client.Verify(client => client.GetSectionsAsync(
            It.Is<PlexSettings>(value => value.Host.Host == expectedHost && value.Token == expectedCredential),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task ListLibrariesAsync_RejectsReplacementCredential_WhenHostIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["token"] = "replacement" };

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
    public async Task ListPlexLibrariesAsync_ReturnsUnprocessableEntity_WhenProviderRejectsCredentials()
    {
        // Arrange
        _client.Setup(client => client.GetSectionsAsync(
                It.IsAny<PlexSettings>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PlexAuthenticationException("Rejected"));
        var group = new PlexLibrariesEndpointGroup();
        var request = new PlexLibrariesRequest { MediaServerId = _id };

        // Act
        var result = await group
            .ListPlexLibrariesAsync(_subject, request, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(((IStatusCodeHttpResult)result).StatusCode, Is.EqualTo(422));
    }
}
