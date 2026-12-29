using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Sabnzbd;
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

namespace Magpie.Test.Extensions.Sabnzbd;

[TestFixture]
public sealed class SabnzbdDownloadClientIntegrationTests
{
    private const string ValidNzb = @"<?xml version=""1.0"" encoding=""utf-8""?>
<nzb xmlns=""http://www.newzbin.com/DTD/2003/nzb"">
  <file subject=""Test File"" date=""1600000000"">
    <segments><segment bytes=""1024"" number=""1"">part1@news</segment></segments>
  </file>
</nzb>";

    private readonly IReadOnlyDictionary<string, string> _settings = new Dictionary<string, string>
    {
        ["host"] = "http://localhost:8070",
        ["apiKey"] = "sab-api-key",
        ["category"] = "movies",
    };

    private Mock<ISabnzbdClient> _client = null!;
    private Mock<IHttpClientFactory> _httpClientFactory = null!;
    private Mock<IIndexerService> _indexerService = null!;
    private MockHttpMessageHandler _mockHttp = null!;
    private SabnzbdDownloadClientIntegration _integration = null!;

    [SetUp]
    public void SetUp()
    {
        _client = new Mock<ISabnzbdClient>(MockBehavior.Strict);
        _httpClientFactory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        _indexerService = new Mock<IIndexerService>(MockBehavior.Strict);
        _mockHttp = new MockHttpMessageHandler();

        var httpClient = _mockHttp.ToHttpClient();
        _httpClientFactory
            .Setup(f => f.CreateClient(SabnzbdDownloadClientIntegration.NzbFileHttpClientName))
            .Returns(httpClient);

        _integration = new SabnzbdDownloadClientIntegration(
            NullLogger<SabnzbdDownloadClientIntegration>.Instance,
            _client.Object,
            _httpClientFactory.Object,
            _indexerService.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _mockHttp.Dispose();
    }

    [Test]
    public void Properties_MatchExpectedUsenetProtocols_WhenCreated()
    {
        // Arrange

        // Act
        var providerType = _integration.ProviderType;
        var displayName = _integration.DisplayName;
        var protocols = _integration.SupportedProtocols.ToArray();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(providerType, Is.EqualTo("sabnzbd"));
            Assert.That(displayName, Is.EqualTo("SABnzbd"));
            Assert.That(protocols, Is.EqualTo(["usenet"]));
            Assert.That(_integration, Is.InstanceOf<IPausableDownloadClient>());
            Assert.That(_integration, Is.InstanceOf<IResumableDownloadClient>());
            Assert.That(_integration, Is.InstanceOf<IForcableDownloadClient>());
            Assert.That(_integration, Is.InstanceOf<IValidatesIntegrationSettings>());
        }
    }

    [Test]
    public async Task ValidateSettingsAsync_ReturnsValid_WhenSettingsComplete()
    {
        // Arrange

        // Act
        var result = await _integration.ValidateSettingsAsync(_settings).ConfigureAwait(false);

        // Assert
        Assert.That(result.IsValid, Is.True);
    }

    [Test]
    public async Task ValidateSettingsAsync_ReturnsInvalid_WhenHostMissing()
    {
        // Arrange
        var missingHostSettings = new Dictionary<string, string>
        {
            ["apiKey"] = "sab-key",
        };

        // Act
        var result = await _integration.ValidateSettingsAsync(missingHostSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Issues.Single().Message, Is.EqualTo("SABnzbd setting host is required."));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsSuccess_WhenVersionAndQueueSucceed()
    {
        // Arrange
        _client.Setup(c => c.GetVersionAsync(It.IsAny<SabnzbdSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("4.2.1");
        _client.Setup(c => c.GetQueueAsync(It.IsAny<SabnzbdSettings>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SabnzbdQueueResponse { Queue = new SabnzbdQueueInfo() });

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True);
            Assert.That(result.Message, Is.EqualTo("Connected to SABnzbd 4.2.1"));
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.None));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsAuthFailure_WhenAuthenticationFails()
    {
        // Arrange
        _client.Setup(c => c.GetVersionAsync(It.IsAny<SabnzbdSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("4.2.1");
        _client.Setup(c => c.GetQueueAsync(It.IsAny<SabnzbdSettings>(), 1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SabnzbdAuthenticationException("API Key Incorrect"));

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Auth));
        }
    }

    [TestCase("3.2.1")]
    [TestCase("3.0.2RC1")]
    public async Task TestConnectionAsync_ReportsVersion_WhenSabnzbdIsTooOld(string version)
    {
        // Arrange
        _client.Setup(c => c.GetVersionAsync(It.IsAny<SabnzbdSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(version);

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Is.EqualTo($"SABnzbd {version} is too old. Use version 3.3 or later."));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsTransient_WhenHttpFails()
    {
        // Arrange
        _client.Setup(c => c.GetVersionAsync(It.IsAny<SabnzbdSettings>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Transient));
        }
    }

    [Test]
    public async Task DownloadReleaseAsync_UploadsNzb_WhenIndexerConnectionProvided()
    {
        // Arrange
        var indexerId = Guid.NewGuid();
        var nzbUrl = new Uri("https://indexer.local/get?id=123");
        var release = new Release
        {
            Title = "Example.Movie.2024",
            Protocol = "usenet",
            InfoUrl = nzbUrl,
        };
        var context = new ReleaseGrabContext
        {
            IndexerConnectionId = indexerId,
        };

        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(ValidNzb, Encoding.UTF8, "application/x-nzb"),
        };
        _indexerService.Setup(s => s.FetchPayloadAsync(indexerId, nzbUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        _client.Setup(c => c.AddNzbFileAsync(
            It.IsAny<SabnzbdSettings>(),
            It.IsAny<byte[]>(),
            "Example.Movie.2024.nzb",
            "Example.Movie.2024",
            "movies",
            0,
            It.IsAny<CancellationToken>()))
            .ReturnsAsync("SABnzbd_nzo_abc123");

        // Act
        var result = await _integration.DownloadReleaseAsync(release, context, _settings, default)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExternalId, Is.EqualTo("SABnzbd_nzo_abc123"));
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Grabbed));
        }
    }

    [Test]
    public async Task DownloadReleaseAsync_UploadsNzb_WhenFallbackToHttpFetch()
    {
        // Arrange
        var nzbUrl = new Uri("https://direct.example.com/download/test.nzb");
        var release = new Release
        {
            Title = "Direct.Release",
            Protocol = "usenet",
            InfoUrl = nzbUrl,
        };
        var context = new ReleaseGrabContext();

        _mockHttp.Expect(HttpMethod.Get, "https://direct.example.com/download/test.nzb")
            .Respond("application/x-nzb", ValidNzb);

        _client.Setup(c => c.AddNzbFileAsync(
            It.IsAny<SabnzbdSettings>(),
            It.IsAny<byte[]>(),
            "test.nzb",
            "Direct.Release",
            "movies",
            0,
            It.IsAny<CancellationToken>()))
            .ReturnsAsync("SABnzbd_nzo_direct");

        // Act
        var result = await _integration.DownloadReleaseAsync(release, context, _settings, default)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExternalId, Is.EqualTo("SABnzbd_nzo_direct"));
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Grabbed));
        }
    }

    [TestCase("apiKey", "")]
    [TestCase("priority", "3")]
    public void DownloadReleaseAsync_RejectsBeforeFetch_WhenClientSettingsAreInvalid(string key, string value)
    {
        // Arrange
        var settings = new Dictionary<string, string>(_settings) { [key] = value };
        var release = new Release
        {
            Title = "Example",
            Protocol = "usenet",
            InfoUrl = new Uri("https://direct.example.com/download/example.nzb"),
        };

        // Act
        var rejection = Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _integration.DownloadReleaseAsync(release, new ReleaseGrabContext(), settings, default));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejection!.Transient, Is.True);
            Assert.That(rejection.Message, Is.EqualTo("The SABnzbd settings are invalid."));
        }

        _httpClientFactory.VerifyNoOtherCalls();
        _client.VerifyNoOtherCalls();
    }

    [TestCase(HttpStatusCode.Unauthorized, true)]
    [TestCase(HttpStatusCode.Forbidden, true)]
    [TestCase(HttpStatusCode.NotFound, false)]
    public void DownloadReleaseAsync_ClassifiesRejection_WhenIndexerRefusesFetch(HttpStatusCode status, bool transient)
    {
        // Arrange
        var release = new Release
        {
            Title = "Example",
            Protocol = "usenet",
            InfoUrl = new Uri("https://direct.example.com/download/example.nzb"),
        };
        _mockHttp.Expect(HttpMethod.Get, "https://direct.example.com/download/example.nzb").Respond(status);

        // Act
        var rejection = Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _integration.DownloadReleaseAsync(release, new ReleaseGrabContext(), _settings, default));

        // Assert
        Assert.That(rejection!.Transient, Is.EqualTo(transient));
    }

    [Test]
    public void DownloadReleaseAsync_ReportsTransientRejection_WhenDirectFetchTimesOut()
    {
        // Arrange
        var release = new Release
        {
            Title = "Example",
            Protocol = "usenet",
            InfoUrl = new Uri("https://direct.example.com/file.nzb"),
        };
        _mockHttp.Expect(release.InfoUrl.AbsoluteUri).Throw(new TaskCanceledException("secret"));

        // Act
        var exception = Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _integration.DownloadReleaseAsync(release, _settings));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Transient, Is.True);
            Assert.That(exception.Message, Does.Not.Contain("secret"));
        }
    }

    [Test]
    public void DownloadReleaseAsync_PropagatesCancellation_WhenCallerCancelsFetch()
    {
        // Arrange
        var release = new Release
        {
            Title = "Example",
            Protocol = "usenet",
            InfoUrl = new Uri("https://direct.example.com/file.nzb"),
        };
        var token = new CancellationToken(canceled: true);

        // Act and Assert
        Assert.CatchAsync<OperationCanceledException>(
            () => _integration.DownloadReleaseAsync(release, _settings, token));
    }

    [Test]
    public void DownloadReleaseAsync_ReportsTransientRejection_WhenPayloadStreamFails()
    {
        // Arrange
        var release = new Release
        {
            Title = "Example",
            Protocol = "usenet",
            InfoUrl = new Uri("https://indexer.test/file.nzb"),
        };
        var context = new ReleaseGrabContext { IndexerConnectionId = Guid.NewGuid() };
        var stream = new Mock<Stream>();
        stream.SetupGet(s => s.CanRead).Returns(true);
        stream.Setup(s => s.CopyToAsync(It.IsAny<Stream>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("secret"));
        using var response = new HttpResponseMessage { Content = new StreamContent(stream.Object) };
        _indexerService.Setup(service => service.FetchPayloadAsync(
            context.IndexerConnectionId.Value,
            release.InfoUrl,
            It.IsAny<CancellationToken>())).ReturnsAsync(response);

        // Act
        var exception = Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _integration.DownloadReleaseAsync(release, context, _settings));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Transient, Is.True);
            Assert.That(exception.Message, Does.Not.Contain("secret"));
        }
    }

    [Test]
    public void DownloadReleaseAsync_ThrowsRejectedException_WhenPayloadIsHtml()
    {
        // Arrange
        var nzbUrl = new Uri("https://direct.example.com/download/error.nzb");
        var release = new Release
        {
            Title = "Error.Release",
            Protocol = "usenet",
            InfoUrl = nzbUrl,
        };
        var context = new ReleaseGrabContext();

        _mockHttp.Expect(HttpMethod.Get, "https://direct.example.com/download/error.nzb")
            .Respond("text/html", "<html><body>Login required</body></html>");

        // Act & Assert
        Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _integration.DownloadReleaseAsync(release, context, _settings, default));
    }

    [TestCase(HttpStatusCode.Unauthorized, "")]
    [TestCase(HttpStatusCode.Forbidden, "")]
    [TestCase(HttpStatusCode.OK, """{"status":false,"error":"API Key Incorrect: sab-api-key"}""")]
    public void DownloadReleaseAsync_ReportsTransientRejection_WhenUploadAuthenticationFails(
        HttpStatusCode status,
        string body)
    {
        // Arrange
        var release = new Release
        {
            Title = "Example",
            Protocol = "usenet",
            InfoUrl = new Uri("https://direct.example.com/download/example.nzb"),
        };
        using var http = _mockHttp.ToHttpClient();
        var integration = new SabnzbdDownloadClientIntegration(
            NullLogger<SabnzbdDownloadClientIntegration>.Instance,
            new SabnzbdClient(http),
            _httpClientFactory.Object,
            _indexerService.Object);
        _mockHttp.Expect(HttpMethod.Get, "https://direct.example.com/download/example.nzb")
            .Respond("application/x-nzb", ValidNzb);
        _mockHttp.Expect(HttpMethod.Post, "http://localhost:8070/api")
            .Respond(status, "application/json", body);

        // Act
        var rejection = Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => integration.DownloadReleaseAsync(release, new ReleaseGrabContext(), _settings, default));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejection!.Transient, Is.True);
            Assert.That(rejection.Message, Is.EqualTo("SABnzbd denied access to the upload."));
        }

        _mockHttp.VerifyNoOutstandingExpectation();
    }

    [Test]
    public void DownloadReleaseAsync_ThrowsRejectedException_WhenSabnzbdRejectsAdd()
    {
        // Arrange
        var nzbUrl = new Uri("https://direct.example.com/download/duplicate.nzb");
        var release = new Release
        {
            Title = "Duplicate.Release",
            Protocol = "usenet",
            InfoUrl = nzbUrl,
        };
        var context = new ReleaseGrabContext();

        _mockHttp.Expect(HttpMethod.Get, "https://direct.example.com/download/duplicate.nzb")
            .Respond("application/x-nzb", ValidNzb);

        _client.Setup(c => c.AddNzbFileAsync(
            It.IsAny<SabnzbdSettings>(),
            It.IsAny<byte[]>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<int?>(),
            It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SabnzbdAddRejectedException("Duplicate NZB"));

        // Act & Assert
        Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _integration.DownloadReleaseAsync(release, context, _settings, default));
    }

    [Test]
    public async Task GetDownloadAsync_ReturnsQueueItem_WhenInQueue()
    {
        // Arrange
        var queueResponse = new SabnzbdQueueResponse
        {
            Queue = new SabnzbdQueueInfo
            {
                Slots =
                [
                    new SabnzbdQueueSlot
                    {
                        NzoId = "nzo-123",
                        Status = "Downloading",
                        Mb = "100.00",
                        MbLeft = "50.00",
                    },
                ],
            },
        };
        _client.Setup(c => c.GetQueueAsync(It.IsAny<SabnzbdSettings>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(queueResponse);

        // Act
        var result = await _integration.GetDownloadAsync("nzo-123", _settings, default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExternalId, Is.EqualTo("nzo-123"));
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Downloading));
            Assert.That(result.ProgressPercent, Is.EqualTo(50m));
        }
    }

    [Test]
    public async Task GetDownloadAsync_ReturnsHistoryItem_WhenInHistory()
    {
        // Arrange
        _client.Setup(c => c.GetQueueAsync(It.IsAny<SabnzbdSettings>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SabnzbdQueueResponse { Queue = new SabnzbdQueueInfo() });

        var historyResponse = new SabnzbdHistoryResponse
        {
            History = new SabnzbdHistoryInfo
            {
                Slots =
                [
                    new SabnzbdHistorySlot
                    {
                        NzoId = "nzo-456",
                        Status = "Completed",
                        Storage = "/media/downloads/Finished",
                    },
                ],
            },
        };
        _client.Setup(c => c.GetHistoryAsync(
            It.IsAny<SabnzbdSettings>(),
            It.IsAny<IReadOnlyCollection<string>>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(historyResponse);

        // Act
        var result = await _integration.GetDownloadAsync("nzo-456", _settings, default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExternalId, Is.EqualTo("nzo-456"));
            Assert.That(result.Status, Is.EqualTo(DownloadStatus.Downloaded));
            Assert.That(result.OutputPath, Is.EqualTo("/media/downloads/Finished"));
        }
    }

    [Test]
    public async Task GetDownloadsAsync_ReturnsBatchResults_WhenItemsInQueueAndHistory()
    {
        // Arrange
        var queueResponse = new SabnzbdQueueResponse
        {
            Queue = new SabnzbdQueueInfo
            {
                Slots =
                [
                    new SabnzbdQueueSlot
                    {
                        NzoId = "nzo-queue-1",
                        Status = "Downloading",
                        Mb = "100.00",
                        MbLeft = "75.00",
                    },
                ],
            },
        };
        var historyResponse = new SabnzbdHistoryResponse
        {
            History = new SabnzbdHistoryInfo
            {
                Slots =
                [
                    new SabnzbdHistorySlot
                    {
                        NzoId = "nzo-history-1",
                        Status = "Completed",
                        Storage = "/downloads/History1",
                    },
                ],
            },
        };

        _client.Setup(c => c.GetQueueAsync(It.IsAny<SabnzbdSettings>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(queueResponse);
        _client.Setup(c => c.GetHistoryAsync(
            It.IsAny<SabnzbdSettings>(),
            It.IsAny<IReadOnlyCollection<string>>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(historyResponse);

        var requested = new[] { "nzo-queue-1", "nzo-history-1", "nzo-missing" };

        // Act
        var batch = await _integration.GetDownloadsAsync(requested, _settings, default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(batch.Statuses.ContainsKey("nzo-queue-1"), Is.True);
            Assert.That(batch.Statuses["nzo-queue-1"].Status, Is.EqualTo(DownloadStatus.Downloading));
            Assert.That(batch.Statuses.ContainsKey("nzo-history-1"), Is.True);
            Assert.That(batch.Statuses["nzo-history-1"].Status, Is.EqualTo(DownloadStatus.Downloaded));
            Assert.That(batch.Statuses.ContainsKey("nzo-missing"), Is.True);
            Assert.That(batch.Statuses["nzo-missing"].Status, Is.EqualTo(DownloadStatus.Failed));
        }
    }

    [Test]
    public async Task GetDownloadsAsync_PreservesOtherResults_WhenOneHistoryBatchFails()
    {
        // Arrange
        var ids = Enumerable.Range(1, 101).Select(i => $"nzo-{i}");
        var empty = new SabnzbdHistoryResponse { History = new SabnzbdHistoryInfo { Slots = [] } };
        _client.Setup(c => c.GetQueueAsync(It.IsAny<SabnzbdSettings>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SabnzbdQueueResponse { Queue = new SabnzbdQueueInfo { Slots = [] } });
        _client.SetupSequence(c => c.GetHistoryAsync(
            It.IsAny<SabnzbdSettings>(),
            It.Is<IReadOnlyCollection<string>>(batch => batch.Count <= 50),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(empty)
            .ThrowsAsync(new HttpRequestException())
            .ReturnsAsync(empty);

        // Act
        var result = await _integration.GetDownloadsAsync(ids, _settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Statuses, Has.Count.EqualTo(51));
            Assert.That(result.Failures, Has.Count.EqualTo(50));
        }
    }

    [Test]
    public async Task RemoveDownloadAsync_DeletesFromQueue_WhenFoundInQueue()
    {
        // Arrange
        var queueResponse = new SabnzbdQueueResponse
        {
            Queue = new SabnzbdQueueInfo
            {
                Slots =
                [
                    new SabnzbdQueueSlot { NzoId = "nzo-to-remove" },
                ],
            },
        };
        _client.Setup(c => c.GetQueueAsync(It.IsAny<SabnzbdSettings>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(queueResponse);
        _client.Setup(c => c.DeleteQueueJobAsync(
            It.IsAny<SabnzbdSettings>(),
            "nzo-to-remove",
            true,
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Act
        var removed = await _integration.RemoveDownloadAsync("nzo-to-remove", true, _settings, default)
            .ConfigureAwait(false);

        // Assert
        Assert.That(removed, Is.True);
    }

    [Test]
    public async Task PauseDownloadAsync_CallsClientPause_WhenCalled()
    {
        // Arrange
        _client.Setup(c => c.PauseJobAsync(It.IsAny<SabnzbdSettings>(), "nzo-p", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Act
        var result = await _integration.PauseDownloadAsync("nzo-p", _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.True);
    }

    [Test]
    public async Task ResumeDownloadAsync_CallsClientResume_WhenCalled()
    {
        // Arrange
        _client.Setup(c => c.ResumeJobAsync(It.IsAny<SabnzbdSettings>(), "nzo-r", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Act
        var result = await _integration.ResumeDownloadAsync("nzo-r", _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.True);
    }

    [Test]
    public async Task ForceStartDownloadAsync_SetsPriorityHigh_WhenCalled()
    {
        // Arrange
        _client.Setup(c => c.SetPriorityAsync(It.IsAny<SabnzbdSettings>(), "nzo-f", 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Act
        var result = await _integration.ForceStartDownloadAsync("nzo-f", _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.True);
    }
}
