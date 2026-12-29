using Magpie.Extensions.Torznab;
using Magpie.Models.Data;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Torznab;

[TestFixture]
public sealed class TorznabReleaseComparerTests
{
    [TestCase("{\"seeders\":9,\"leechers\":0}", "{\"seeders\":2,\"leechers\":50}", -1)]
    [TestCase("{\"seeders\":2,\"leechers\":1}", "{\"seeders\":2,\"leechers\":5}", 1)]
    [TestCase("{\"seeders\":2,\"leechers\":1}", null, 0)]
    public void Compare_PrefersMorePeers_WhenBothReleasesReportThem(string left, string? right, int expected)
    {
        // Arrange
        var first = new Release { Title = "First", Protocol = "torrent", Properties = left };
        var second = new Release { Title = "Second", Protocol = "torrent", Properties = right };

        // Act
        var result = new TorznabReleaseComparer().Compare(first, second);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }
}
