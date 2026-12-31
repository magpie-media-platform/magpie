using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Transmission;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Integrations;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Services;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Transmission;

[TestFixture]
public class TransmissionDownloadClientIntegrationTests
{
    private const string Endpoint = "http://localhost:9091/transmission/rpc";
    private const string Hash = "abcdef0123456789abcdef0123456789abcdef01";
    private const string Magnet = $"magnet:?xt=urn:btih:{Hash}&dn=test";

    private const string TorrentPayload =
        "d8:announce31:http://tracker.example/announce4:infod6:lengthi100e4:name8:test.bin" +
        "12:piece lengthi65536e6:pieces20:01234567890123456789ee";

    private const string TorrentInfoHash = "067315e2ae9e7c3287f7c338df2fdc6e8f551a5c";

    private static readonly IReadOnlyDictionary<string, string> DefaultSettings =
        new Dictionary<string, string>
        {
            ["host"] = "http://localhost:9091"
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
        factory.Setup(f => f.CreateClient(TransmissionDownloadClientIntegration.TorrentFileHttpClientName))
            .Returns(() => new HttpClient(_handler, disposeHandler: false));
        _integration = new TransmissionDownloadClientIntegration(
            new TransmissionClient(_httpClient, TimeProvider.System),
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
    public async Task ValidateSettingsAsync_Valid_WhenHostIsAbsoluteUrl()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://transmission.local:9091"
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
            ["host"] = "ftp://transmission.local:9091"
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

    [TestCase(true)]
    [TestCase(false)]
    public async Task DownloadReleaseAsync_SubmitsMagnet_WhenLinkRedirectsToOne(bool throughIndexer)
    {
        // Arrange
        var link = new Uri("http://indexer.local/download/1");
        var indexerId = Guid.NewGuid();
        using var redirect = new HttpResponseMessage(HttpStatusCode.Moved)
        {
            Headers = { Location = new Uri(Magnet) }
        };
        _indexer.Setup(i => i.FetchPayloadAsync(indexerId, link, It.IsAny<CancellationToken>()))
            .ReturnsAsync(redirect);
        _handler.When(HttpMethod.Get, link.AbsoluteUri).Respond(() => Task.FromResult(redirect));
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("\"filename\":\"magnet:")
            .Respond("application/json", """
                {"result":"success","arguments":{"torrent-added":{
                    "hashString":"abcdef0123456789abcdef0123456789abcdef01"
                }}}
                """);
        var release = new Release { Title = "Test", Protocol = "torrent", InfoUrl = link };
        var context = new ReleaseGrabContext { IndexerConnectionId = throughIndexer ? indexerId : null };

        // Act
        var result = await _integration.DownloadReleaseAsync(release, context, DefaultSettings).ConfigureAwait(false);

        // Assert
        Assert.That(result.ExternalId, Is.EqualTo(Hash));
    }

    [Test]
    public void DownloadReleaseAsync_RejectsTransiently_WhenIndexerTimesOut()
    {
        // Arrange
        var release = new Release
        {
            Title = "Test",
            Protocol = "torrent",
            InfoUrl = new Uri("http://indexer.local/release.torrent")
        };
        _handler.Expect(HttpMethod.Get, release.InfoUrl.AbsoluteUri)
            .Throw(new TaskCanceledException("The request timed out.", new TimeoutException()));

        // Act
        var error = Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _integration.DownloadReleaseAsync(release, DefaultSettings));

        // Assert
        Assert.That(error!.Transient, Is.True);
    }

    [Test]
    public void DownloadReleaseAsync_PropagatesTimeout_WhenDaemonMayHaveAcceptedTorrent()
    {
        // Arrange
        var release = new Release
        {
            Title = "Test",
            Protocol = "torrent",
            InfoUrl = new Uri(Magnet)
        };
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-add")
            .Throw(new TaskCanceledException("The request timed out.", new TimeoutException()));

        // Act & Assert
        Assert.CatchAsync<OperationCanceledException>(
            () => _integration.DownloadReleaseAsync(release, DefaultSettings));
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
            .WithPartialContent("torrent-add")
            .WithPartialContent("\"metainfo\":\"ZDg6YW5ub3VuY2UzMTpodHRw")
            .Respond("application/json", """
                {"result":"success","arguments":{
                  "torrent-added":{"hashString":"067315e2ae9e7c3287f7c338df2fdc6e8f551a5c"}}}
                """);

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
            .WithPartialContent("torrent-get")
            .Respond("application/json", """{"result":"success","arguments":{"torrents":null}}""");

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
    public async Task RemoveDownloadAsync_ConfirmsAbsence_WhenDaemonReturnsNoTorrent()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-get")
            .WithPartialContent(Hash)
            .Respond("application/json", """{"result":"success","arguments":{"torrents":[]}}""");

        // Act
        var removed = await _integration.RemoveDownloadAsync(Hash, true, DefaultSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(removed, Is.False);
            Assert.That(_integration.ReportsMissingDownloads, Is.True);
            _handler.VerifyNoOutstandingExpectation();
        }
    }

    [Test]
    public void RemoveDownloadAsync_RejectsMismatchedResponse_WhenDaemonReturnsAnotherTorrent()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-get")
            .Respond("application/json", """
                {"result":"success","arguments":{"torrents":[{"hashString":"other"}]}}
                """);

        // Act & Assert
        Assert.ThrowsAsync<JsonException>(() => _integration.RemoveDownloadAsync(Hash, true, DefaultSettings));
    }

    [Test]
    public async Task GetDownloadsAsync_FailsRequestedHash_WhenDaemonConfirmsAbsence()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("torrent-get")
            .Respond("application/json", """{"result":"success","arguments":{"torrents":[]}}""");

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
