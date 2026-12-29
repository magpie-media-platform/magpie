using Magpie.Extensions.Deluge;
using Magpie.Models.Enums;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Deluge;

[TestFixture]
public class DelugeStateExtensionsTests
{
    [TestCase("Downloading", DownloadStatus.Downloading)]
    [TestCase("Allocating", DownloadStatus.Downloading)]
    [TestCase("Checking", DownloadStatus.Downloading)]
    [TestCase("Seeding", DownloadStatus.Downloaded)]
    [TestCase("Queued", DownloadStatus.Queued)]
    public void ToMappingResult_StatusWithoutReason_WhenStateIsActive(string state, DownloadStatus expected)
    {
        // Arrange

        // Act
        var result = state.ToMappingResult(null, 50.0m, 0, 0, false, false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(result.StatusReason, Is.Null);
        }
    }

    [Test]
    public void ToMappingResult_Paused_WhenPausedAndIncomplete()
    {
        // Arrange

        // Act
        var result = "Paused".ToMappingResult(null, 45.0m, 0, 0, false, false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Paused));
            Assert.That(result.StatusReason, Is.Null);
            Assert.That(result.HeldByPolicy, Is.False);
        }
    }

    [Test]
    public void ToMappingResult_DownloadedAndReleased_WhenPausedAndComplete()
    {
        // Arrange

        // Act
        var result = "Paused".ToMappingResult(null, 100.0m, 0, 0, false, false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Downloaded));
            Assert.That(result.StatusReason, Is.Null);
            Assert.That(result.HeldByPolicy, Is.False);
        }
    }

    [Test]
    public void ToMappingResult_FailedWithReason_WhenStateIsError()
    {
        // Arrange

        // Act
        var result = "Error".ToMappingResult("Permission denied", 50.0m, 0, 0, false, false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Failed));
            Assert.That(result.StatusReason, Is.EqualTo("Deluge error: Permission denied"));
        }
    }

    [TestCase("Seeding", 1.2, 2.0, true, false, true)]
    [TestCase("Seeding", 2.5, 2.0, true, false, false)]
    [TestCase("Seeding", 2.5, 2.0, false, false, true)]
    [TestCase("Paused", 1.0, 2.0, true, false, false)]
    [TestCase("Paused", 1.0, 2.0, true, true, true)]
    [TestCase("Paused", 2.5, 2.0, true, true, false)]
    [TestCase("Queued", 1.0, 2.0, true, false, true)]
    public void ToMappingResult_UsesDaemonHold_WhenComplete(
        string state,
        double ratio,
        double stopRatio,
        bool stopAtRatio,
        bool sessionPaused,
        bool expected)
    {
        // Arrange

        // Act
        var mapping = state.ToMappingResult(null, 100m, ratio, stopRatio, stopAtRatio, sessionPaused);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mapping.Status, Is.EqualTo(DownloadStatus.Downloaded));
            Assert.That(mapping.HeldByPolicy, Is.EqualTo(expected));
        }
    }
}
