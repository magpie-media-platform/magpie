using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Sabnzbd;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Sdk.Diagnostics;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Sabnzbd;

[TestFixture]
public sealed class SabnzbdCategoryDiagnosticTests
{
    private Mock<ISabnzbdClient> _client = null!;
    private DiagnosticContext _context = null!;
    private IDiagnosticCheck _subject = null!;

    [SetUp]
    public void SetUp()
    {
        _client = new Mock<ISabnzbdClient>(MockBehavior.Strict);
        _context = new DiagnosticContext
        {
            DownloadClients =
            [
                new DownloadClient
                {
                    Id = new Guid("11111111-1111-1111-1111-111111111111"),
                    Name = "Usenet Box",
                    ProviderType = "sabnzbd",
                    Enabled = true,
                    Settings = new Dictionary<string, string>
                    {
                        ["host"] = "https://sab.test",
                        ["apiKey"] = "key",
                    },
                },
            ],
        };
        _subject = new SabnzbdCategoryDiagnostic(_client.Object);
    }

    [Test]
    public async Task RunAsync_ReturnsInfo_WhenCategoryIsMissing()
    {
        // Arrange
        _client.Setup(c => c.GetCategoriesAsync(It.IsAny<SabnzbdSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["tv"]);

        // Act
        var findings = await _subject.RunAsync(_context).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(findings, Has.Count.EqualTo(1));
            Assert.That(findings[0].DiagnosticCheckId, Is.EqualTo("sabnzbd.config.category-missing"));
            Assert.That(findings[0].Severity, Is.EqualTo(DiagnosticFindingSeverity.Info));
            Assert.That(findings[0].AffectedEntity, Is.EqualTo("DownloadClient:11111111-1111-1111-1111-111111111111"));
            Assert.That(findings[0].Detail, Does.Contain("magpie"));
        }
    }

    [Test]
    public async Task RunAsync_ReturnsEmpty_WhenCategoryIsConfigured()
    {
        // Arrange
        _client.Setup(c => c.GetCategoriesAsync(It.IsAny<SabnzbdSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["tv"]);

        _context.DownloadClients[0].Settings["category"] = "tv";

        // Act
        var findings = await _subject.RunAsync(_context).ConfigureAwait(false);

        // Assert
        Assert.That(findings, Is.Empty);
    }

    [Test]
    public async Task RunAsync_ReturnsEmpty_WhenClientIsDisabled()
    {
        // Arrange
        _context.DownloadClients[0].Enabled = false;

        // Act
        var findings = await _subject.RunAsync(_context).ConfigureAwait(false);

        // Assert
        Assert.That(findings, Is.Empty);
    }
}
