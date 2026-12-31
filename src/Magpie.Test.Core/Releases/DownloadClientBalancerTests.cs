using System;

using Magpie.Core.Releases;
using Magpie.Models.Data;

using NUnit.Framework;

namespace Magpie.Test.Core.Releases;

[TestFixture]
public sealed class DownloadClientBalancerTests
{
    [Test]
    public void Reserve_RotatesTiesAndCountsOutstandingGrabs_WhenScopesOverlap()
    {
        var balancer = new DownloadClientBalancer();
        var a = new DownloadClient { Id = Guid.NewGuid(), ProviderType = "torrent", Name = "A" };
        var b = a with { Id = Guid.NewGuid(), Name = "B" };

        using (var first = balancer.Reserve([a, b], null))
        {
            Assert.That(first.Client, Is.SameAs(a));
            using (var second = balancer.Reserve([a, b], null))
            {
                Assert.That(second.Client, Is.SameAs(b));
            }

            using var third = balancer.Reserve([a, b], null);
            Assert.That(third.Client, Is.SameAs(b));
        }

        using (var fourth = balancer.Reserve([a, b], null))
        {
            Assert.That(fourth.Client, Is.SameAs(a));
        }

        using var fifth = balancer.Reserve([a, b], null);
        Assert.That(fifth.Client, Is.SameAs(b));
    }
}
