using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Deluge;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Integrations;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Deluge;

[TestFixture]
public class DelugeDownloadClientIntegrationTests
{
    private const string Endpoint = "http://localhost:8112/json";
    private const string Hash = "abcdef0123456789abcdef0123456789abcdef01";
    private const string Magnet = $"magnet:?xt=urn:btih:{Hash}&dn=test";

    private const string TorrentPayload =
        "d8:announce31:http://tracker.example/announce4:infod6:lengthi100e4:name8:test.bin" +
        "12:piece lengthi65536e6:pieces20:01234567890123456789ee";

    private const string TorrentInfoHash = "067315e2ae9e7c3287f7c338df2fdc6e8f551a5c";

    private const string FileTree =
        "d4:infod9:file treed8:test.bind0:d6:lengthi100e11:pieces root32:01234567890123456789012345678901eee";

    private const string V2Torrent =
        FileTree + "12:meta versioni2e4:name8:test.bin12:piece lengthi65536ee12:piece layersdee";

    private const string HybridTorrent =
        FileTree + "6:lengthi100e12:meta versioni2e4:name8:test.bin12:piece lengthi65536e" +
        "6:pieces20:01234567890123456789e12:piece layersdee";

    private static readonly IReadOnlyDictionary<string, string> DefaultSettings =
        new Dictionary<string, string>
        {
            ["host"] = "http://localhost:8112",
            ["password"] = "secret"
        };

    private static readonly byte[] TorrentBytes = Encoding.ASCII.GetBytes(TorrentPayload);

    private MockHttpMessageHandler _handler = null!;
    private HttpClient _httpClient = null!;
    private Mock<IIndexerService> _indexer = null!;
    private IDownloadClientIntegration _integration = null!;

    [SetUp]
    public void SetUp()
    {
        _handler = new MockHttpMessageHandler();
        _httpClient = new HttpClient(_handler);
        _indexer = new Mock<IIndexerService>(MockBehavior.Strict);
        var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        factory.Setup(f => f.CreateClient(DelugeDownloadClientIntegration.TorrentFileHttpClientName))
            .Returns(() => new HttpClient(_handler, disposeHandler: false));
        _integration = new DelugeDownloadClientIntegration(
            new DelugeClient(_httpClient, TimeProvider.System, NullLogger<DelugeClient>.Instance),
            factory.Object,
            _indexer.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _httpClient.Dispose();
        _handler.Dispose();
    }

    [Test]
    public async Task ValidateSettingsAsync_Valid_WhenHostAndPassProvided()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://deluge.local:8112",
            ["password"] = "secret"
        };

        // Act
        var result = await ((IValidatesIntegrationSettings)_integration).ValidateSettingsAsync(settings)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.True);
            Assert.That(result.Issues, Is.Empty);
        }
    }

    [Test]
    public async Task ValidateSettingsAsync_Invalid_WhenHostIsNotHttp()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "ftp://deluge.local:8112",
            ["password"] = "secret"
        };

        // Act
        var result = await ((IValidatesIntegrationSettings)_integration).ValidateSettingsAsync(settings)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Issues, Has.Count.EqualTo(1));
            Assert.That(result.Issues[0].Message, Does.Not.Contain("Parameter"));
        }
    }

    [Test]
    public async Task ValidateSettingsAsync_Invalid_WhenPasswordIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://deluge.local:8112"
        };

        // Act
        var result = await ((IValidatesIntegrationSettings)_integration).ValidateSettingsAsync(settings)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Issues, Has.Count.EqualTo(1));
            Assert.That(result.Issues[0].Message, Does.Not.Contain("Parameter"));
        }
    }

    [TestCase(HttpStatusCode.OK, "<html>Sign in</html>", false)]
    [TestCase(HttpStatusCode.OK, "", false)]
    [TestCase(HttpStatusCode.ServiceUnavailable, "Down", true)]
    [TestCase(HttpStatusCode.TooManyRequests, "Slow down", true)]
    [TestCase(HttpStatusCode.Forbidden, "Sign in", true)]
    public void DownloadReleaseAsync_RejectsPayload_WhenIndexerFails(
        HttpStatusCode status,
        string body,
        bool transient)
    {
        // Arrange
        var release = new Release
        {
            Title = "Test",
            Protocol = "torrent",
            InfoUrl = new Uri("http://indexer.local/release.torrent")
        };
        _handler.Expect(HttpMethod.Get, release.InfoUrl.AbsoluteUri).Respond(status, "text/html", body);

        // Act
        var error = Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _integration.DownloadReleaseAsync(release, DefaultSettings));

        // Assert
        Assert.That(error!.Transient, Is.EqualTo(transient));
    }

    [Test]
    public void DownloadReleaseAsync_RejectsTransiently_WhenAuthenticatedResponseReadFails()
    {
        // Arrange
        var release = new Release
        {
            Title = "Test",
            Protocol = "torrent",
            InfoUrl = new Uri("http://indexer.local/release.torrent")
        };
        var context = new ReleaseGrabContext { IndexerConnectionId = Guid.NewGuid() };
        var stream = new Mock<Stream>();
        stream.Setup(s => s.CopyToAsync(It.IsAny<Stream>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("The response ended early for passkey=secret."));
        _indexer.Setup(indexer => indexer.FetchPayloadAsync(
                context.IndexerConnectionId.Value,
                release.InfoUrl,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream.Object) });

        // Act
        var error = Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _integration.DownloadReleaseAsync(release, context, DefaultSettings));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Transient, Is.True);
            Assert.That(error.Message, Does.Not.Contain("secret"));
        }
    }

    [Test]
    public void DownloadReleaseAsync_PropagatesCancellation_WhenCallerCancelsIndexerRequest()
    {
        // Arrange
        var release = new Release
        {
            Title = "Test",
            Protocol = "torrent",
            InfoUrl = new Uri("http://indexer.local/release.torrent")
        };
        using var cancellation = new CancellationTokenSource();
        _handler.Expect(HttpMethod.Get, release.InfoUrl.AbsoluteUri).Respond(async _ =>
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            throw new OperationCanceledException(cancellation.Token);
        });

        // Act & Assert
        Assert.CatchAsync<OperationCanceledException>(
            () => _integration.DownloadReleaseAsync(release, DefaultSettings, cancellation.Token));
    }

    [Test]
    public void DownloadReleaseAsync_DoesNotSubmit_WhenAlreadyCancelled()
    {
        // Arrange
        var release = new Release
        {
            Title = "Test",
            Protocol = "torrent",
            InfoUrl = new Uri(Magnet)
        };

        // Act & Assert
        Assert.CatchAsync<OperationCanceledException>(
            () => _integration.DownloadReleaseAsync(release, DefaultSettings, new CancellationToken(true)));
    }

    [TestCase(V2Torrent, "0b39507e5c9a9082bad70bf309f2940c671c8849")]
    [TestCase(HybridTorrent, "ae8c5d10f904ab4ca0df029f8b98a8f388c78eb6")]
    [TestCase(HybridTorrent, "64044563897a25039a0a2535319d86507cf79dbc")]
    public async Task DownloadReleaseAsync_ReusesDaemonId_WhenTorrentWasAlreadyAdded(string file, string id)
    {
        // Arrange
        var release = new Release
        {
            Title = "Test",
            Protocol = "torrent",
            InfoUrl = new Uri("http://indexer.local/release.torrent")
        };
        _handler.Expect(HttpMethod.Get, release.InfoUrl.AbsoluteUri).Respond("application/x-bittorrent", file);
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("auth.login")
            .Respond("application/json", """{"result":true,"error":null,"id":1}""");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("web.connected")
            .Respond("application/json", """{"result":true,"error":null,"id":2}""");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("web.get_hosts")
            .Respond("application/json", """{"result":[["host","localhost",58846]],"error":null,"id":3}""");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("core.get_torrents_status")
            .WithPartialContent(id)
            .Respond("application/json", $$$"""
                {"result":{"{{{id}}}":{"state":"Downloading"}},"error":null,"id":4}
                """);

        // Act
        var result = await _integration.DownloadReleaseAsync(release, DefaultSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExternalId, Is.EqualTo(id));
            _handler.VerifyNoOutstandingExpectation();
        }
    }

    [Test]
    public async Task DownloadReleaseAsync_SubmitsFile_WhenIndexerReturnsAuthenticatedPayload()
    {
        // Arrange
        var release = new Release
        {
            Title = "Test",
            Protocol = "torrent",
            InfoUrl = new Uri("http://indexer.local/release.torrent")
        };
        var context = new ReleaseGrabContext { IndexerConnectionId = Guid.NewGuid() };
        _indexer.Setup(indexer => indexer.FetchPayloadAsync(
                context.IndexerConnectionId.Value,
                release.InfoUrl,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(TorrentBytes) });
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("auth.login")
            .Respond("application/json", """{"result":true,"error":null,"id":1}""");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("web.connected")
            .Respond("application/json", """{"result":true,"error":null,"id":2}""");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("web.get_hosts")
            .Respond("application/json", """{"result":[["host","localhost",58846]],"error":null,"id":3}""");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", """{"result":{},"error":null,"id":4}""");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.add_torrent_file")
            .WithPartialContent("067315e2ae9e7c3287f7c338df2fdc6e8f551a5c.torrent")
            .WithPartialContent("ZDg6YW5ub3VuY2UzMTpodHRw")
            .Respond("application/json", """
                {"result":"067315e2ae9e7c3287f7c338df2fdc6e8f551a5c","error":null,"id":5}
                """);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("label.get_labels")
            .Respond("application/json", """{"result":null,"error":{"code":2},"id":6}""");

        // Act
        var result = await _integration.DownloadReleaseAsync(release, context, DefaultSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExternalId, Is.EqualTo(TorrentInfoHash));
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Grabbed));
            _handler.VerifyNoOutstandingExpectation();
        }
    }

    [TestCase("[]", "Configure exactly one daemon in the Deluge Web UI.")]
    [TestCase("""[["first"],["second"]]""", "Configure exactly one daemon in the Deluge Web UI.")]
    [TestCase("null", "Deluge did not return a valid RPC response.")]
    public async Task TestConnectionAsync_ReportsCause_WhenDaemonSelectionFails(string hosts, string expected)
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("auth.login")
            .Respond("application/json", """{"result":true,"error":null,"id":1}""");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("web.connected")
            .Respond("application/json", """{"result":false,"error":null,"id":2}""");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("web.get_hosts")
            .Respond("application/json", $$"""{"result":{{hosts}},"error":null,"id":3}""");

        // Act
        var result = await _integration.TestConnectionAsync(DefaultSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Fatal));
            Assert.That(result.Message, Is.EqualTo(expected));
        }
    }

    [TestCase(HttpStatusCode.Unauthorized, ConfigurationFailureKind.Auth)]
    [TestCase(HttpStatusCode.Forbidden, ConfigurationFailureKind.Auth)]
    [TestCase(HttpStatusCode.MisdirectedRequest, ConfigurationFailureKind.Fatal)]
    [TestCase(HttpStatusCode.BadGateway, ConfigurationFailureKind.Transient)]
    [TestCase(HttpStatusCode.NotFound, ConfigurationFailureKind.NotFound)]
    public async Task TestConnectionAsync_ReportsFailureKind_WhenHttpRequestFails(
        HttpStatusCode status,
        ConfigurationFailureKind expected)
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint).Respond(status);

        // Act
        var result = await _integration.TestConnectionAsync(DefaultSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task GetDownloadsAsync_ReportsIndividualFailures_WhenClientReturnsNoStatusPayload()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("auth.login")
            .Respond("application/json", """{"result":true,"error":null,"id":1}""");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("web.connected")
            .Respond("application/json", """{"result":true,"error":null,"id":2}""");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("web.get_hosts")
            .Respond("application/json", """{"result":[["host","localhost",58846]],"error":null,"id":3}""");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", """{"result":null,"error":null,"id":4}""");

        // Act
        var result = await _integration.GetDownloadsAsync([Hash, Hash, "other"], DefaultSettings)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Statuses, Is.Empty);
            Assert.That(result.Failures.Keys, Is.EquivalentTo([Hash, "other"]));
            _handler.VerifyNoOutstandingExpectation();
        }
    }

    [Test]
    public async Task GetDownloadsAsync_FailsRequestedHash_WhenDaemonConfirmsAbsence()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("auth.login")
            .Respond("application/json", """{"result":true,"error":null,"id":1}""");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("web.connected")
            .Respond("application/json", """{"result":true,"error":null,"id":2}""");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("web.get_hosts")
            .Respond("application/json", """{"result":[["host","localhost",58846]],"error":null,"id":3}""");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("core.get_torrents_status")
            .Respond("application/json", """{"result":{},"error":null,"id":4}""");

        // Act
        var result = await _integration.GetDownloadsAsync([Hash, Hash], DefaultSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Failures, Is.Empty);
            Assert.That(result.Statuses, Has.Count.EqualTo(1));
            Assert.That(result.Statuses[Hash].Status, Is.EqualTo(DownloadStatus.Failed));
            Assert.That(result.Statuses[Hash].StatusReason, Is.EqualTo("Torrent not found in client"));
        }
    }
}
