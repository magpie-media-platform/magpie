using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

using Magpie.Extensions.Sabnzbd;
using Magpie.Models;
using Magpie.Models.Enums;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Sabnzbd;

[TestFixture]
public sealed class SabnzbdClientTests
{
    private const string Endpoint = "https://example.test/sab/api";

    private readonly Dictionary<string, string> _settings = new()
    {
        ["host"] = "https://example.test/sab",
        ["apiKey"] = "secret",
    };

    private MockHttpMessageHandler _handler = null!;
    private HttpClient _http = null!;
    private SabnzbdClient _client = null!;
    private SabnzbdDownloadClientIntegration _integration = null!;

    [SetUp]
    public void SetUp()
    {
        _handler = new MockHttpMessageHandler();
        _http = _handler.ToHttpClient();
        _client = new SabnzbdClient(_http);
        _integration = new SabnzbdDownloadClientIntegration(
            NullLogger<SabnzbdDownloadClientIntegration>.Instance,
            _client,
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<IIndexerService>());
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _handler.Dispose();
    }

    [Test]
    public async Task TestConnectionAsync_NamesTheAccessSettings_WhenSabnzbdBlocksTheHostName()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, Endpoint).WithQueryString("mode=version").Respond(HttpStatusCode.Forbidden);

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        Assert.That(result.Message, Does.Contain("host_whitelist"));
    }

    [TestCase("Extracting", true)]
    [TestCase("Verifying", false)]
    public void RemoveDownloadAsync_Fails_WhenJobIsInPostProcessing(string status, bool deleteFiles)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, Endpoint).WithQueryString("mode=queue")
            .Respond("application/json", """{"queue":{"slots":[]}}""");
        _handler.Expect(HttpMethod.Get, Endpoint).WithQueryString("mode=history")
            .Respond("application/json", $$$"""
                {"history":{"slots":[{"nzo_id":"job","status":"{{{status}}}"}]}}
                """);

        // Act & Assert
        Assert.ThrowsAsync<InvalidOperationException>(
            () => _integration.RemoveDownloadAsync("job", deleteFiles, _settings));
    }

    [TestCase(0, true)]
    [TestCase(42, true)]
    [TestCase(-1, false)]
    public async Task ForceStartDownloadAsync_ChecksPosition_WhenPriorityChanges(int position, bool expected)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, Endpoint)
            .WithQueryString("mode=queue&name=priority&value=job&value2=2&apikey=secret")
            .Respond("application/json", $"{{\"position\":{position}}}");

        // Act
        var result = await _integration.ForceStartDownloadAsync("job", _settings).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public async Task GetDownloadsAsync_ReportsWaitingJobsAsQueued_WhenAnotherJobDownloads()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, Endpoint).WithQueryString("mode=queue").Respond("application/json", """
            {"queue":{"status":"Downloading","slots":[
              {"nzo_id":"held","status":"Paused","priority":"Normal"},
              {"nzo_id":"active","status":"Downloading","priority":"Normal"},
              {"nzo_id":"waiting","status":"Downloading","mb":"51200.00","mbleft":"27750.40","priority":"Normal"},
              {"nzo_id":"forced","status":"Downloading","priority":"Force"}
            ]}}
            """);

        // Act
        var result = await _integration.GetDownloadsAsync(["active", "waiting", "forced"], _settings)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Statuses["active"].Status, Is.EqualTo(DownloadStatus.Downloading));
            Assert.That(result.Statuses["waiting"].Status, Is.EqualTo(DownloadStatus.Queued));
            Assert.That(result.Statuses["waiting"].ProgressPercent, Is.EqualTo(45.8m));
            Assert.That(result.Statuses["forced"].Status, Is.EqualTo(DownloadStatus.Downloading));
        }
    }

    [Test]
    public async Task GetDownloadsAsync_ReadsTheQueue_WhenAnotherJobHasNoPriorityName()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, Endpoint).WithQueryString("mode=queue").Respond("application/json", """
            {"queue":{"status":"Paused","slots":[
              {"nzo_id":"other","status":"Grabbing","priority":0},
              {"nzo_id":"job","status":"Downloading","priority":"Force"}
            ]}}
            """);

        // Act
        var result = await _integration.GetDownloadsAsync(["job"], _settings).ConfigureAwait(false);

        // Assert
        Assert.That(result.Statuses["job"].Status, Is.EqualTo(DownloadStatus.Downloading));
    }

    [Test]
    public async Task GetDownloadsAsync_FindsJob_WhenSabnzbdArchivedIt()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, Endpoint).WithQueryString("mode=queue")
            .Respond("application/json", """{"queue":{"slots":[]}}""");
        _handler.Expect(HttpMethod.Get, Endpoint).WithQueryString("mode=history&nzo_ids=job&limit=1")
            .Respond("application/json", """{"history":{"slots":[]}}""");
        _handler.Expect(HttpMethod.Get, Endpoint).WithQueryString("mode=history&nzo_ids=job&limit=1&archive=1")
            .Respond("application/json", """
                {"history":{"slots":[{"nzo_id":"job","status":"Completed","storage":"/final"}]}}
                """);

        // Act
        var result = await _integration.GetDownloadsAsync(["job"], _settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Statuses["job"].Status, Is.EqualTo(DownloadStatus.Downloaded));
            Assert.That(result.Statuses["job"].OutputPath, Is.EqualTo("/final"));
        }
    }

    [Test]
    public async Task GetDownloadsAsync_FindsOlderJob_WhenRecentHistoryIsFull()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, Endpoint)
            .WithQueryString("mode=queue&apikey=secret")
            .Respond("application/json", """{"queue":{"slots":[{"nzo_id":"active","status":"Paused"}]}}""");
        _handler.Expect(HttpMethod.Get, Endpoint)
            .WithQueryString("mode=history&nzo_ids=older&limit=1&apikey=secret")
            .Respond("application/json", """
                {"history":{"slots":[
                  {"nzo_id":"older","status":"Completed","storage":"/final"},
                  {"nzo_id":"active","status":"Failed"}
                ]}}
                """);

        // Act
        var result = await _integration.GetDownloadsAsync(["active", "older"], _settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Failures, Is.Empty);
            Assert.That(result.Statuses["active"].Status, Is.EqualTo(DownloadStatus.Paused));
            Assert.That(result.Statuses["older"].OutputPath, Is.EqualTo("/final"));
        }
    }

    [TestCase("Downloading")]
    [TestCase("Fetching")]
    [TestCase("Checking")]
    public async Task GetDownloadsAsync_ReportsPausedTransfersExceptForcedJobs_WhenQueueIsPaused(string status)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("mode=queue")
            .Respond("application/json", $$$"""
                {"queue":{"status":"Paused","slots":[
                  {"nzo_id":"normal","status":"{{{status}}}","priority":"Normal","mb":"100.00","mbleft":"63.00"},
                  {"nzo_id":"forced","status":"Downloading","priority":"Force"},
                  {"nzo_id":"failed","status":"Failed","priority":"Low"}
                ]}}
                """);

        // Act
        var result = await _integration.GetDownloadsAsync(["normal", "forced", "failed"], _settings)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Statuses["normal"].Status, Is.EqualTo(DownloadStatus.Paused));
            Assert.That(result.Statuses["normal"].StatusReason, Is.EqualTo("SABnzbd queue paused"));
            Assert.That(result.Statuses["normal"].ProgressPercent, Is.EqualTo(37m));
            Assert.That(result.Statuses["forced"].Status, Is.EqualTo(DownloadStatus.Downloading));
            Assert.That(result.Statuses["failed"].Status, Is.EqualTo(DownloadStatus.Failed));
        }
    }

    [TestCase("{}")]
    [TestCase("null")]
    [TestCase("""{"queue":{}}""")]
    [TestCase("""{"queue":{"slots":null}}""")]
    public async Task GetDownloadsAsync_ReportsLookupFailure_WhenQueueIsInvalid(string json)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, Endpoint).Respond("application/json", json);
        _handler.When(Endpoint).Respond("application/json", """{"history":{"slots":[]}}""");

        // Act
        var result = await _integration.GetDownloadsAsync(["job"], _settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Statuses, Is.Empty);
            Assert.That(result.Failures["job"], Is.InstanceOf<JsonException>());
        }
    }

    [TestCase("{}")]
    [TestCase("null")]
    [TestCase("""{"status":true,"nzo_ids":[]}""")]
    [TestCase("""{"status":true,"nzo_ids":[""]}""")]
    [TestCase("""{"status":false,"error":"API Key Incorrect","nzo_ids":["job"]}""")]
    [TestCase("""{"status":true,"error":"API Key Incorrect"}""")]
    public void AddNzbFileAsync_PreservesUncertainty_WhenAcceptanceIsUnclear(string response)
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithQueryString("mode=addfile&output=json&apikey=secret")
            .Respond("application/json", response);

        // Act and Assert
        Assert.ThrowsAsync<JsonException>(() => _client.AddNzbFileAsync(
            SabnzbdSettings.Parse(_settings),
            [1],
            "test.nzb",
            "test",
            "movies",
            0,
            default));
    }

    [TestCase("Invalid NZB", false)]
    [TestCase("Service temporarily unavailable", true)]
    public void AddNzbFileAsync_ReportsRejection_WhenServerRejectsFile(string error, bool transient)
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .Respond("application/json", $$"""{"status":false,"error":"{{error}}"}""");

        // Act
        var rejection = Assert.ThrowsAsync<SabnzbdAddRejectedException>(() => _client.AddNzbFileAsync(
            SabnzbdSettings.Parse(_settings),
            [1],
            "test.nzb",
            "test",
            "movies",
            0,
            default));

        // Assert
        Assert.That(rejection!.Transient, Is.EqualTo(transient));
    }

    [TestCase(true, "1", "Failed")]
    [TestCase(false, "0", "Completed")]
    public async Task RemoveDownloadAsync_UsesRequestedFilePolicy_WhenJobIsInHistory(
        bool deleteFiles,
        string flag,
        string status)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("mode=queue")
            .Respond("application/json", """{"queue":{"slots":[]}}""");
        _handler.Expect(Endpoint).WithQueryString("mode=history&nzo_ids=older&limit=1")
            .Respond("application/json", $$$"""{"history":{"slots":[{"nzo_id":"older","status":"{{{status}}}"}]}}""");
        _handler.Expect(Endpoint).WithQueryString($"mode=history&name=delete&value=older&del_files={flag}")
            .Respond("application/json", """{"status":true}""");

        // Act
        var removed = await _integration.RemoveDownloadAsync("older", deleteFiles, _settings).ConfigureAwait(false);

        // Assert
        Assert.That(removed, Is.True);
    }

    [Test]
    public void RemoveDownloadAsync_Throws_WhenCompletedFilesCannotBeDeleted()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("mode=queue")
            .Respond("application/json", """{"queue":{"slots":[]}}""");
        _handler.Expect(Endpoint).WithQueryString("mode=history&nzo_ids=older&limit=1")
            .Respond("application/json", """{"history":{"slots":[{"nzo_id":"older","status":"Completed"}]}}""");

        // Act
        var exception = Assert.ThrowsAsync<InvalidOperationException>(
            () => _integration.RemoveDownloadAsync("older", true, _settings));

        // Assert
        Assert.That(exception!.Message, Is.EqualTo("SABnzbd cannot delete the files of a completed job."));
    }

    [Test]
    public void RemoveDownloadAsync_Throws_WhenTheServerRefuses()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("mode=queue")
            .Respond("application/json", """{"queue":{"slots":[{"nzo_id":"job","status":"Queued"}]}}""");
        _handler.Expect(Endpoint).WithQueryString("mode=queue&name=delete&value=job&del_files=1")
            .Respond("application/json", """{"status":false}""");

        // Act
        var exception = Assert.ThrowsAsync<InvalidOperationException>(
            () => _integration.RemoveDownloadAsync("job", true, _settings));

        // Assert
        Assert.That(exception!.Message, Is.EqualTo("SABnzbd refused to remove the job."));
    }

    [TestCase("""[]""", false)]
    [TestCase("""[{"nzo_id":"job","status":"Downloading"}]""", false)]
    [TestCase("""[{"nzo_id":"job","status":"Paused"}]""", true)]
    public async Task PauseDownloadAsync_ConfirmsQueueState_WhenServerAcknowledgesId(string slots, bool expected)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("mode=queue&name=pause&value=job")
            .Respond("application/json", """{"status":true,"nzo_ids":["job"]}""");
        _handler.Expect(Endpoint).WithQueryString("mode=queue")
            .Respond("application/json", $"{{\"queue\":{{\"slots\":{slots}}}}}");

        // Act
        var result = await _integration.PauseDownloadAsync("job", _settings).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
        _handler.VerifyNoOutstandingExpectation();
    }

    [TestCase("""[]""", false)]
    [TestCase("""[{"nzo_id":"job","status":"Paused"}]""", false)]
    [TestCase("""[{"nzo_id":"job","status":"Queued"}]""", false)]
    [TestCase("""[{"nzo_id":"job","status":"Propagating"}]""", false)]
    [TestCase("""[{"nzo_id":"job","status":"Downloading"}]""", true)]
    public async Task ResumeDownloadAsync_ConfirmsQueueState_WhenServerAcknowledgesId(string slots, bool expected)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("mode=queue&name=resume&value=job")
            .Respond("application/json", """{"status":true,"nzo_ids":["job"]}""");
        _handler.Expect(Endpoint).WithQueryString("mode=queue")
            .Respond("application/json", $"{{\"queue\":{{\"slots\":{slots}}}}}");

        // Act
        var result = await _integration.ResumeDownloadAsync("job", _settings).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
        _handler.VerifyNoOutstandingExpectation();
    }

    [TestCase("Downloading", "Normal", false)]
    [TestCase("Queued", "Normal", false)]
    [TestCase("Propagating", "Normal", false)]
    [TestCase("Downloading", "Force", true)]
    public async Task ResumeDownloadAsync_ConfirmsOnlyForcedTransfers_WhenQueueIsPaused(
        string status,
        string priority,
        bool expected)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("mode=queue&name=resume&value=job")
            .Respond("application/json", """{"status":true,"nzo_ids":["job"]}""");
        _handler.Expect(Endpoint).WithQueryString("mode=queue")
            .Respond("application/json", $$$"""
                {"queue":{"status":"Paused","slots":[
                    {"nzo_id":"job","status":"{{{status}}}","priority":"{{{priority}}}"}
                ]}}
                """);

        // Act
        var result = await _integration.ResumeDownloadAsync("job", _settings).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
        _handler.VerifyNoOutstandingExpectation();
    }

    [Test]
    public async Task TestConnectionAsync_ReportsAuthFailure_WhenVersionRequiresAuthentication()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, Endpoint).Respond(HttpStatusCode.Unauthorized);

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Auth));
    }
}
