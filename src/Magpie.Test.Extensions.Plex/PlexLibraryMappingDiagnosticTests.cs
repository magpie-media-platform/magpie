using System;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Plex;
using Magpie.Models.Data;
using Magpie.Sdk.Diagnostics;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Plex;

[TestFixture]
public sealed class PlexLibraryMappingDiagnosticTests
{
    private Mock<ISettingsService> _settingsService = null!;
    private DiagnosticContext _context = null!;
    private IDiagnosticCheck _subject = null!;

    [SetUp]
    public void SetUp()
    {
        _settingsService = new Mock<ISettingsService>();
        _context = new DiagnosticContext
        {
            MediaServers =
            [
                new MediaServer
                {
                    Id = new Guid("00000000-0000-0000-0000-000000000001"),
                    Name = "Living room",
                    ProviderType = "plex",
                    Enabled = true,
                    Settings = { ["libraryMappings"] = "[{\"rootFolderPath\":\"/data/other\"}]" },
                },
            ],
        };
        _subject = new PlexLibraryMappingDiagnostic(
            NullLogger<PlexLibraryMappingDiagnostic>.Instance,
            _settingsService.Object);
    }

    [Test]
    public async Task RunAsync_ReportsMapping_WhenPathContainsInvalidCharacters()
    {
        // Arrange
        _context.MediaServers[0].Settings["libraryMappings"] = """[{"rootFolderPath":"bad\u0000path"}]""";
        _context.RootFolders = [new RootFolder { Name = "Movies", Path = "/data/movies", ContentType = "movie" }];

        // Act
        var findings = await _subject.RunAsync(_context).ConfigureAwait(false);

        // Assert
        Assert.That(findings, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task RunAsync_RequestsMappingUpdate_WhenMappedPathIsParentOfRootFolder()
    {
        // Arrange
        _context.RootFolders =
        [
            new RootFolder
            {
                Name = "Movies",
                Path = "/data/other/movies",
                ContentType = "movie"
            }
        ];
        _settingsService
            .Setup(service => service.GetInstanceNameAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("Home Lab");

        // Act
        var findings = await _subject.RunAsync(_context).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(findings, Has.Count.EqualTo(1));
            Assert.That(
                findings[0].Detail,
                Is.EqualTo(
                    "The Plex library mapping points to /data/other, which is not a configured " +
                    "Home Lab root folder. Update the library mapping to use a configured root folder."));
        }
    }

    [Test]
    [Platform("Linux")]
    public async Task RunAsync_ReportsUnknownFolder_WhenPathCaseDiffersOnLinux()
    {
        // Arrange
        _context.RootFolders =
        [
            new RootFolder
            {
                Name = "Other",
                Path = "/data/Other",
                ContentType = "movie"
            }
        ];

        // Act
        var findings = await _subject.RunAsync(_context).ConfigureAwait(false);

        // Assert
        Assert.That(findings, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task RunAsync_ReturnsNoWarning_WhenPathsReferToTheSameDirectory()
    {
        // Arrange
        _context.RootFolders =
        [
            new RootFolder
            {
                Name = "Other",
                Path = "/data/./other/",
                ContentType = "movie"
            }
        ];

        // Act
        var findings = await _subject.RunAsync(_context).ConfigureAwait(false);

        // Assert
        Assert.That(findings, Is.Empty);
    }
}
