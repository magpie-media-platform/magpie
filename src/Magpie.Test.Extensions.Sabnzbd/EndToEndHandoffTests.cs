using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using Magpie.Extensions.Newznab;
using Magpie.Extensions.Sabnzbd;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Integrations;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Sabnzbd;

[TestFixture]
public sealed class EndToEndHandoffTests
{
    private const string RssWithApiKeyXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<rss version=""2.0"" xmlns:newznab=""http://www.newznab.com/DTD/2010/feeds/attributes/"">
  <channel>
    <title>NZBGeek</title>
    <item>
      <title>Test.Show.S01E01.1080p</title>
      <guid isPermaLink=""false"">item-999</guid>
      <link>https://api.nzbgeek.info/api?t=get&amp;id=999&amp;apikey=geek-secret-key</link>
      <enclosure url=""https://api.nzbgeek.info/api?t=get&amp;id=999&amp;apikey=geek-secret-key"" length=""104857600"" type=""application/x-nzb"" />
      <pubDate>Mon, 01 Jan 2024 12:00:00 +0000</pubDate>
      <newznab:attr name=""category"" value=""5000"" />
      <newznab:attr name=""size"" value=""104857600"" />
    </item>
  </channel>
</rss>";

    private const string ValidNzbContent = @"<?xml version=""1.0"" encoding=""utf-8""?>
<nzb xmlns=""http://www.newzbin.com/DTD/2003/nzb"">
  <file subject=""Test.Show.S01E01.mkv"" date=""1700000000"">
    <segments><segment bytes=""104857600"" number=""1"">seg1@usenet</segment></segments>
  </file>
</nzb>";

    private const string NewznabErrorXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<error code=""100"" description=""Incorrect user credentials"" />";

    private readonly IReadOnlyDictionary<string, string> _indexerSettings = new Dictionary<string, string>
    {
        ["apiKey"] = "geek-secret-key",
    };

    private readonly IReadOnlyDictionary<string, string> _sabnzbdSettings = new Dictionary<string, string>
    {
        ["host"] = "http://sabnzbd.local:8080",
        ["apiKey"] = "sab-secret",
        ["category"] = "tv",
    };

    private MockHttpMessageHandler _handler = null!;
    private HttpClient _http = null!;
    private SabnzbdDownloadClientIntegration _downloads = null!;
    private readonly ReleaseGrabContext _context = new() { IndexerConnectionId = Guid.NewGuid() };

    [SetUp]
    public void SetUp()
    {
        _handler = new MockHttpMessageHandler();
        _http = _handler.ToHttpClient();
        var integration = new NewznabIndexerIntegration(
            new NewznabPreset("nzbgeek", "NZBGeek", "https://api.nzbgeek.info"),
            new NewznabClient(_http),
            NullLogger<NewznabIndexerIntegration>.Instance);
        var indexers = new Mock<IIndexerService>(MockBehavior.Strict);
        indexers.Setup(s => s.FetchPayloadAsync(
            _context.IndexerConnectionId!.Value,
            It.IsAny<Uri>(),
            It.IsAny<CancellationToken>()))
            .Returns<Guid, Uri, CancellationToken>((_, url, ct) =>
                integration.FetchPayloadAsync(url, _indexerSettings, ct));
        _downloads = new SabnzbdDownloadClientIntegration(
            NullLogger<SabnzbdDownloadClientIntegration>.Instance,
            new SabnzbdClient(_http),
            Mock.Of<IHttpClientFactory>(),
            indexers.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _handler.Dispose();
    }

    [Test]
    public async Task DownloadReleaseAsync_UploadsAuthenticatedPayload_WhenReleaseComesFromNewznab()
    {
        // Arrange
        var release = NewznabXmlParser.ParseReleases(XDocument.Parse(RssWithApiKeyXml))[0];
        _handler.Expect(HttpMethod.Get, "https://api.nzbgeek.info/api")
            .WithExactQueryString("t=get&id=999&apikey=geek-secret-key")
            .Respond("application/x-nzb", ValidNzbContent);
        _handler.Expect(HttpMethod.Post, "http://sabnzbd.local:8080/api")
            .WithExactQueryString("mode=addfile&output=json&apikey=sab-secret")
            .With(request => request.Content is MultipartFormDataContent)
            .WithPartialContent("Test.Show.S01E01.1080p.nzb")
            .WithPartialContent("seg1@usenet")
            .WithPartialContent("name=cat")
            .Respond("application/json", """{"status":true,"nzo_ids":["SABnzbd_nzo_endtoend123"]}""");

        // Act
        var info = await _downloads.DownloadReleaseAsync(release, _context, _sabnzbdSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(release.InfoUrl!.Query, Is.EqualTo("?t=get&id=999&apikey="));
            Assert.That(info.ExternalId, Is.EqualTo("SABnzbd_nzo_endtoend123"));
            Assert.That(info.Status, Is.EqualTo(DownloadStatus.Grabbed));
        }
    }

    [TestCase("https://api.nzbgeek.info/api?t=get&id=999")]
    [TestCase("https://api.nzbgeek.info/Band%22Live%22.nzb")]
    public async Task DownloadReleaseAsync_PreservesJobName_WhenFilenameContainsQuotes(string url)
    {
        // Arrange
        var release = NewznabXmlParser.ParseReleases(XDocument.Parse(RssWithApiKeyXml))[0] with
        {
            Title = "Band \"Live\" 2025",
            InfoUrl = new Uri(url),
        };
        _handler.Expect(HttpMethod.Get, "https://api.nzbgeek.info/*")
            .Respond("application/x-nzb", ValidNzbContent);
        _handler.Expect(HttpMethod.Post, "http://sabnzbd.local:8080/api")
            .WithPartialContent("filename=release.nzb")
            .WithPartialContent("Band \"Live\" 2025")
            .Respond("application/json", """{"status":true,"nzo_ids":["job"]}""");

        // Act
        var info = await _downloads.DownloadReleaseAsync(release, _context, _sabnzbdSettings).ConfigureAwait(false);

        // Assert
        Assert.That(info.ExternalId, Is.EqualTo("job"));
    }

    [Test]
    public void DownloadReleaseAsync_RejectsBeforeUpload_WhenIndexerReturnsAnError()
    {
        // Arrange
        var release = NewznabXmlParser.ParseReleases(XDocument.Parse(RssWithApiKeyXml))[0];
        _handler.Expect(HttpMethod.Get, "https://api.nzbgeek.info/api")
            .Respond("text/xml", NewznabErrorXml);

        // Act
        var error = Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _downloads.DownloadReleaseAsync(release, _context, _sabnzbdSettings));

        // Assert
        Assert.That(error.Message, Does.Contain("Incorrect user credentials"));
    }
}
