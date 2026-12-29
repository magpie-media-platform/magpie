using Magpie.Extensions.Transmission;
using Magpie.Models.Enums;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Transmission;

[TestFixture]
public class TransmissionStateExtensionsTests
{
    [TestCase(1, DownloadStatus.Downloading)]
    [TestCase(2, DownloadStatus.Downloading)]
    [TestCase(3, DownloadStatus.Queued)]
    [TestCase(4, DownloadStatus.Downloading)]
    [TestCase(5, DownloadStatus.Downloaded)]
    [TestCase(6, DownloadStatus.Downloaded)]
    public void ToMappingResult_StatusWithoutReason_WhenStateIsActive(int status, DownloadStatus expected)
    {
        // Arrange

        // Act
        var result = status.ToMappingResult(0, null, complete: false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(result.StatusReason, Is.Null);
        }
    }

    [Test]
    public void ToMappingResult_Paused_WhenStoppedAndIncomplete()
    {
        // Arrange

        // Act
        var result = 0.ToMappingResult(0, null, complete: false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Paused));
            Assert.That(result.StatusReason, Is.Null);
            Assert.That(result.HeldByPolicy, Is.False);
        }
    }

    [Test]
    public void ToMappingResult_DownloadedAndReleased_WhenStoppedAndComplete()
    {
        // Arrange

        // Act
        var result = 0.ToMappingResult(0, null, complete: true);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Downloaded));
            Assert.That(result.StatusReason, Is.Null);
            Assert.That(result.HeldByPolicy, Is.False);
        }
    }

    [Test]
    public void ToMappingResult_FailedWithReason_WhenLocalError()
    {
        // Arrange

        // Act
        var result = 4.ToMappingResult(3, "disk full", complete: false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Failed));
            Assert.That(result.StatusReason, Is.EqualTo("Transmission error: disk full"));
        }
    }

    [TestCase(0, true, DownloadStatus.Downloaded, false)]
    [TestCase(4, false, DownloadStatus.Downloading, false)]
    [TestCase(5, true, DownloadStatus.Downloaded, true)]
    [TestCase(6, true, DownloadStatus.Downloaded, true)]
    public void ToMappingResult_PreservesTransferAndHold_WhenTrackerReportsError(
        int status,
        bool complete,
        DownloadStatus expected,
        bool held)
    {
        // Arrange

        // Act
        var result = status.ToMappingResult(2, "tracker rejected", complete);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(result.HeldByPolicy, Is.EqualTo(held));
        }
    }

    [Test]
    public void ToMappingResult_StatusUnchanged_WhenTrackerWarning()
    {
        // Arrange

        // Act
        var result = 4.ToMappingResult(1, "connection timeout", complete: false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Downloading));
            Assert.That(result.StatusReason, Is.Null);
        }
    }

    [TestCase(6, true)]
    [TestCase(5, true)]
    [TestCase(0, false)]
    public void ToMappingResult_UsesDaemonHold_WhenComplete(int status, bool expected)
    {
        // Arrange

        // Act
        var mapping = status.ToMappingResult(0, null, complete: true);

        // Assert
        Assert.That(mapping.HeldByPolicy, Is.EqualTo(expected));
    }
}
