using System;

using Magpie.Extensions.Sabnzbd;
using Magpie.Models.Enums;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Sabnzbd;

[TestFixture]
public sealed class SabnzbdStatusMappingTests
{
    [TestCase("Paused", DownloadStatus.Paused, null)]
    [TestCase("Queued", DownloadStatus.Queued, null)]
    [TestCase("Propagating", DownloadStatus.Queued, "Propagating")]
    [TestCase("Downloading", DownloadStatus.Downloading, null)]
    [TestCase("Extracting", DownloadStatus.Downloading, "Extracting")]
    [TestCase("Repairing", DownloadStatus.Downloading, "Repairing")]
    [TestCase("Verifying", DownloadStatus.Downloading, "Verifying")]
    [TestCase("Completed", DownloadStatus.Downloading, "Waiting for history")]
    [TestCase("Failed", DownloadStatus.Failed, "SABnzbd queue failure")]
    public void ProjectQueueSlot_MapsStatusCorrectly_WhenStatusProvided(
        string rawStatus,
        DownloadStatus expectedStatus,
        string? expectedReason)
    {
        // Arrange
        var slot = new SabnzbdQueueSlot
        {
            NzoId = "nzo-123",
            Status = rawStatus,
            Mb = "100.00",
            MbLeft = "54.50",
        };

        // Act
        var result = SabnzbdStatusMapping.ProjectQueueSlot("ext-123", slot, queuePaused: false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExternalId, Is.EqualTo("ext-123"));
            Assert.That(result.Status, Is.EqualTo(expectedStatus));
            Assert.That(result.StatusReason, Is.EqualTo(expectedReason));
            Assert.That(result.ProgressPercent, Is.EqualTo(45.5m));
            Assert.That(result.OutputPath, Is.Null);
        }
    }

    [Test]
    public void ProjectQueueSlot_ThrowsArgumentNullException_WhenSlotNull()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => SabnzbdStatusMapping.ProjectQueueSlot("ext-1", null!, false));
    }

    [Test]
    public void ProjectHistorySlot_MapsCompletedStatusAndStoragePath_WhenCompleted()
    {
        // Arrange
        var slot = new SabnzbdHistorySlot
        {
            NzoId = "nzo-456",
            Status = "Completed",
            Storage = "/downloads/complete/CompletedMovie",
        };

        // Act
        var result = SabnzbdStatusMapping.ProjectHistorySlot("ext-456", slot);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExternalId, Is.EqualTo("ext-456"));
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Downloaded));
            Assert.That(result.ProgressPercent, Is.EqualTo(100m));
            Assert.That(result.OutputPath, Is.EqualTo("/downloads/complete/CompletedMovie"));
            Assert.That(result.StatusReason, Is.Null);
        }
    }

    [Test]
    public void ProjectHistorySlot_MapsFailedStatusAndFailMessage_WhenFailed()
    {
        // Arrange
        var slot = new SabnzbdHistorySlot
        {
            NzoId = "nzo-789",
            Status = "Failed",
            FailMessage = "Par2 repair failed - missing blocks",
            Storage = "/downloads/incomplete/FailedMovie",
        };

        // Act
        var result = SabnzbdStatusMapping.ProjectHistorySlot("ext-789", slot);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExternalId, Is.EqualTo("ext-789"));
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Failed));
            Assert.That(result.StatusReason, Is.EqualTo("Par2 repair failed - missing blocks"));
            Assert.That(result.OutputPath, Is.Null);
        }
    }

    [Test]
    public void ProjectHistorySlot_MapsPostProcessingStatus_WhenExtracting()
    {
        // Arrange
        var slot = new SabnzbdHistorySlot
        {
            NzoId = "nzo-999",
            Status = "Extracting",
            Storage = "/downloads/complete/ExtractingMovie",
        };

        // Act
        var result = SabnzbdStatusMapping.ProjectHistorySlot("ext-999", slot);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Downloading));
            Assert.That(result.StatusReason, Is.EqualTo("Extracting"));
            Assert.That(result.ProgressPercent, Is.EqualTo(99m));
            Assert.That(result.OutputPath, Is.Null);
        }
    }

    [TestCase("Queued", DownloadStatus.Queued)]
    [TestCase("Fetching", DownloadStatus.Downloading)]
    [TestCase("Unknown", DownloadStatus.Downloading)]
    [TestCase("Completed", DownloadStatus.Downloading)]
    public void ProjectHistorySlot_WithholdsOutput_WhenJobIsNotComplete(string status, DownloadStatus expected)
    {
        // Arrange
        var slot = new SabnzbdHistorySlot { Status = status };

        // Act
        var result = SabnzbdStatusMapping.ProjectHistorySlot("job", slot);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(result.OutputPath, Is.Null);
        }
    }

    [Test]
    public void ProjectHistorySlot_ThrowsArgumentNullException_WhenSlotNull()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => SabnzbdStatusMapping.ProjectHistorySlot("ext-1", null!));
    }
}
