using System;

using Magpie.Extensions.Newznab;
using Magpie.Models.Data;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Newznab;

[TestFixture]
public class NewznabReleaseComparerTests
{
    private readonly NewznabReleaseComparer _comparer = new();

    [Test]
    public void CanCompare_ReturnsTrue_WhenReleasePropertiesHasGrabs()
    {
        // Arrange
        var release = new Release
        {
            Title = "Release",
            Protocol = "usenet",
            Properties = "{\"grabs\":10}",
        };

        // Act
        var canCompare = _comparer.CanCompare(release);

        // Assert
        Assert.That(canCompare, Is.True);
    }

    [Test]
    public void CanCompare_ReturnsFalse_WhenReleasePropertiesLacksGrabs()
    {
        // Arrange
        var release = new Release
        {
            Title = "Release",
            Protocol = "usenet",
            Properties = "{\"files\":1}",
        };

        // Act
        var canCompare = _comparer.CanCompare(release);

        // Assert
        Assert.That(canCompare, Is.False);
    }

    [Test]
    public void Compare_OrdersByGrabsDescending_WhenBothReleasesHaveGrabs()
    {
        // Arrange
        var highGrabs = new Release
        {
            Title = "High",
            Protocol = "usenet",
            Properties = "{\"grabs\":100}",
        };
        var lowGrabs = new Release
        {
            Title = "Low",
            Protocol = "usenet",
            Properties = "{\"grabs\":10}",
        };

        // Act
        var result = _comparer.Compare(highGrabs, lowGrabs);

        // Assert
        Assert.That(result, Is.LessThan(0));
    }

    [Test]
    public void Compare_ReturnsZero_WhenGrabsAreEqual()
    {
        // Arrange
        var releaseA = new Release
        {
            Title = "A",
            Protocol = "usenet",
            Properties = "{\"grabs\":50}",
        };
        var releaseB = new Release
        {
            Title = "B",
            Protocol = "usenet",
            Properties = "{\"grabs\":50}",
        };

        // Act
        var result = _comparer.Compare(releaseA, releaseB);

        // Assert
        Assert.That(result, Is.EqualTo(0));
    }
}
