using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Torznab;
using Magpie.Models;
using Magpie.Models.Api;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Torznab;

[TestFixture]
public sealed class TorznabIndexerIntegrationTests
{
    private const string Feed = "http://jackett:9117/api/v2.0/indexers/example/results/torznab/";

    private const string Capabilities = """
        <caps>
          <server title="Jackett" />
          <limits default="100" max="100" />
          <searching>
            <search available="yes" supportedParams="q" />
            <tv-search available="yes" supportedParams="q,season,ep,tvdbid" />
            <movie-search available="yes" supportedParams="q,imdbid" />
            <music-search available="no" supportedParams="q" />
          </searching>
          <categories><category id="2000" name="Movies" /></categories>
        </caps>
        """;

    private const string Results = """
        <rss version="2.0" xmlns:atom="http://www.w3.org/2005/Atom" xmlns:torznab="http://torznab.com/schemas/2015/feed">
          <channel>
            <atom:link href="http://jackett:9117/" rel="self" type="application/rss+xml" />
            <item>
              <title>Example.Movie.2024.1080p</title>
              <guid>https://tracker.example/details/7?passkey=private</guid>
              <pubDate>Sat, 14 Mar 2026 17:10:42 -0400</pubDate>
              <size>1500</size>
              <grabs>12</grabs>
              <link>http://jackett:9117/dl/example/?jackett_apikey=secret&amp;path=abc&amp;file=Example</link>
              <category>2000</category>
              <enclosure url="http://jackett:9117/dl/example/?jackett_apikey=secret&amp;path=abc&amp;file=Example" length="1500" type="application/x-bittorrent" />
              <torznab:attr name="category" value="2000" />
              <torznab:attr name="category" value="100044" />
              <torznab:attr name="imdb" value="0133093" />
              <torznab:attr name="imdbid" value="tt0133093" />
              <torznab:attr name="seeders" value="10" />
              <torznab:attr name="peers" value="13" />
              <torznab:attr name="infohash" value="0123456789ABCDEF0123456789ABCDEF01234567" />
              <torznab:attr name="downloadvolumefactor" value="0.5" />
            </item>
            <item>
              <title>Magnet.Only.2024</title>
              <guid>42</guid>
              <link>magnet:?xt=urn:btih:89abcdef0123456789abcdef0123456789abcdef</link>
            </item>
            <item>
              <title>No.Link.2024</title>
              <guid>43</guid>
              <link></link>
            </item>
          </channel>
        </rss>
        """;

    private Dictionary<string, string> _settings = null!;
    private MockHttpMessageHandler _http = null!;
    private TorznabIndexerIntegration _subject = null!;

    [SetUp]
    public void SetUp()
    {
        _settings = new Dictionary<string, string>
        {
            ["baseUrl"] = "http://jackett:9117/api/v2.0/indexers/example/results/torznab/",
            ["apiKey"] = "secret"
        };
        _http = new MockHttpMessageHandler();
        _http.When(Feed).WithQueryString("t", "caps").WithQueryString("apikey", "secret")
            .Respond("application/xml", Capabilities);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(clients => clients.CreateClient("magpie.torznab")).Returns(() => new HttpClient(_http, false));
        _subject = new TorznabIndexerIntegration(factory.Object, NullLogger<TorznabIndexerIntegration>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
    }

    [Test]
    public async Task SearchAsync_ReadsEveryUsableRelease_WhenTheFeedHasResults()
    {
        // Arrange
        _http.When(Feed).WithExactQueryString("t=movie&q=Example&cat=2000&limit=20&apikey=secret")
            .Respond("application/rss+xml", Results);
        var request = new ReleaseSearchRequest { Title = "Example", Categories = ["2000"] };

        // Act
        var releases = (await _subject.SearchAsync(request, _settings, CancellationToken.None).ConfigureAwait(false))
            .ToArray();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                releases.Select(release => release.Title),
                Is.EqualTo(["Example.Movie.2024.1080p", "Magnet.Only.2024"]));
            Assert.That(releases[0].Protocol, Is.EqualTo("torrent"));
            Assert.That(releases[0].Size, Is.EqualTo(1500));
            Assert.That(releases[0].PublishDate, Is.EqualTo(new DateTime(2026, 3, 14, 21, 10, 42, DateTimeKind.Utc)));
            Assert.That(releases[0].Categories, Is.EqualTo(["2000", "100044"]));
            Assert.That(
                releases[0].Properties,
                Is.EqualTo("{\"seeders\":10,\"leechers\":3,\"grabs\":12,\"downloadvolumefactor\":0.5}"));
            Assert.That(
                releases[0].ExternalIds.Select(id => (id.Source, id.Value)),
                Is.EqualTo([("imdb", "tt0133093")]));
            Assert.That(
                releases.SelectMany(release => release.IdentityKeys).Select(key => (key.Authority, key.Value)),
                Is.EqualTo(
                [
                    ("btih", "0123456789abcdef0123456789abcdef01234567"),
                    ("btih", "89abcdef0123456789abcdef0123456789abcdef")
                ]));
            Assert.That(
                releases[1].InfoUrl!.OriginalString,
                Is.EqualTo("magnet:?xt=urn:btih:89abcdef0123456789abcdef0123456789abcdef"));
        }
    }

    [Test]
    public async Task SearchAsync_KeepsNoAccountData_WhenTheFeedContainsIt()
    {
        // Arrange
        _http.When(Feed).WithQueryString("t", "search").Respond("application/rss+xml", Results);
        var request = new ReleaseSearchRequest { Title = "Example" };

        // Act
        var release = (await _subject.SearchAsync(request, _settings, CancellationToken.None).ConfigureAwait(false))
            .First();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                release.InfoUrl!.AbsoluteUri,
                Is.EqualTo("http://jackett:9117/dl/example/?jackett_apikey=&path=abc&file=Example"));
            Assert.That(release.ExternalId, Does.StartWith("url:").And.Not.Contains("private"));
        }
    }

    [TestCase("tvdbid", "121361", "2", null, "t=tvsearch&season=2&tvdbid=121361&cat=5000&limit=20&apikey=secret")]
    [TestCase("tvdbid", "121361", "2", "5", "t=tvsearch&season=2&ep=5&tvdbid=121361&cat=5000&limit=20&apikey=secret")]
    public async Task SearchAsync_SendsTheShowId_WhenTheIndexerSupportsIt(
        string parameter,
        string value,
        string season,
        string? episode,
        string expectedQuery)
    {
        // Arrange
        var search = _http.When(Feed).WithExactQueryString(expectedQuery)
            .Respond("application/rss+xml", "<rss><channel /></rss>");
        var criteria = new Dictionary<string, IReadOnlyList<string>> { ["season"] = [season] };
        if (episode is not null)
        {
            criteria["episode"] = [episode];
        }

        var request = new ReleaseSearchRequest
        {
            IdSearchParameter = parameter,
            IdSearchValue = value,
            Criteria = criteria,
            Categories = ["5000"]
        };

        // Act
        await _subject.SearchAsync(request, _settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(_http.GetMatchCount(search), Is.EqualTo(1));
    }

    [TestCase("Example Show Season 1", "1", null, "t=tvsearch&q=Example Show S01&cat=5000&limit=20&apikey=secret")]
    [TestCase("Example Show S01E02", "1", "2", "t=tvsearch&q=Example Show S01E02&cat=5000&limit=20&apikey=secret")]
    [TestCase("Example Show Season 0", "0", null, "t=tvsearch&q=Example Show S00&cat=5000&limit=20&apikey=secret")]
    [TestCase("Example Show", "1", "2", "t=tvsearch&q=Example Show S01E02&cat=5000&limit=20&apikey=secret")]
    [TestCase("Example Show", "0", "5", "t=tvsearch&q=Example Show S00E05&cat=5000&limit=20&apikey=secret")]
    public async Task SearchAsync_NamesTheSeasonOnce_WhenItSearchesByTitle(
        string title,
        string season,
        string? episode,
        string expectedQuery)
    {
        // Arrange
        var search = _http.When(Feed).WithExactQueryString(expectedQuery)
            .Respond("application/rss+xml", "<rss><channel /></rss>");
        var criteria = new Dictionary<string, IReadOnlyList<string>> { ["season"] = [season] };
        if (episode is not null)
        {
            criteria["episode"] = [episode];
        }

        var request = new ReleaseSearchRequest { Title = title, Criteria = criteria, Categories = ["5000"] };

        // Act
        await _subject.SearchAsync(request, _settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(_http.GetMatchCount(search), Is.EqualTo(1));
    }

    [Test]
    public async Task SearchAsync_LeavesSpecialsToTheTitleSearch_WhenItSearchesById()
    {
        // Arrange
        var search = _http.When(Feed).WithQueryString("t", "tvsearch").Respond("application/rss+xml", Results);
        var request = new ReleaseSearchRequest
        {
            IdSearchParameter = "tvdbid",
            IdSearchValue = "121361",
            Criteria = new Dictionary<string, IReadOnlyList<string>> { ["season"] = ["0"], ["episode"] = ["5"] },
            Categories = ["5000"]
        };

        // Act
        await _subject.SearchAsync(request, _settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(_http.GetMatchCount(search), Is.Zero);
    }

    [Test]
    public async Task SearchAsync_IncludesAudiobooks_WhenItSearchesForBooks()
    {
        // Arrange
        var search = _http.When(Feed).WithExactQueryString("t=search&q=Example&cat=7000,3030&limit=20&apikey=secret")
            .Respond("application/rss+xml", "<rss><channel /></rss>");
        var request = new ReleaseSearchRequest { Title = "Example", Categories = ["books"] };

        // Act
        await _subject.SearchAsync(request, _settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(_http.GetMatchCount(search), Is.EqualTo(1));
    }

    [Test]
    public async Task SearchAsync_SearchesNothingElse_WhenTheIndexerDoesNotSupportTheId()
    {
        // Arrange
        var search = _http.When(Feed).WithQueryString("t", "movie").Respond("application/rss+xml", Results);
        var request = new ReleaseSearchRequest
        {
            IdSearchParameter = "tmdbid",
            IdSearchValue = "603",
            Categories = ["2000"]
        };

        // Act
        var releases = await _subject.SearchAsync(request, _settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(releases, Is.Empty);
            Assert.That(_http.GetMatchCount(search), Is.Zero);
        }
    }

    [TestCase("tt0133093", 2)]
    [TestCase("tt7654321", 1)]
    public async Task SearchAsync_DropsReleasesWithAnotherId_WhenItSearchesById(string id, int expected)
    {
        // Arrange
        _http.When(Feed).WithQueryString("t", "movie").Respond("application/rss+xml", Results);
        var request = new ReleaseSearchRequest
        {
            IdSearchParameter = "imdbid",
            IdSearchValue = id,
            Categories = ["2000"]
        };

        // Act
        var releases = await _subject.SearchAsync(request, _settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(releases.Count(), Is.EqualTo(expected));
    }

    [TestCase(
        "http://jackett:9117/dl/example/?jackett_apikey=&path=abc",
        "http://jackett:9117/dl/example/?jackett_apikey=secret&path=abc")]
    [TestCase(
        "http://jackett:9117/1/download?apikey=&link=abc",
        "http://jackett:9117/1/download?apikey=secret&link=abc")]
    public async Task FetchPayloadAsync_AddsTheKey_WhenTheServerIsTheConfiguredOne(string stored, string expected)
    {
        // Arrange
        _http.When(expected).Respond("application/x-bittorrent", "torrent");

        // Act
        using var response = await _subject.FetchPayloadAsync(new Uri(stored), _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(response!.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [TestCase("https://tracker.example/file.torrent", HttpStatusCode.OK)]
    [TestCase("magnet:?xt=urn:btih:89abcdef0123456789abcdef0123456789abcdef", HttpStatusCode.Redirect)]
    public async Task FetchPayloadAsync_FollowsTheLinkToTheTorrentOrMagnet_WhenTheServerRedirects(
        string target,
        HttpStatusCode expected)
    {
        // Arrange
        _http.When("http://jackett:9117/dl/example/").Respond(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri(target);
            return redirect;
        });
        _http.When("https://tracker.example/file.torrent").With(request => request.RequestUri!.Query.Length == 0)
            .Respond("application/x-bittorrent", "torrent");

        // Act
        using var response = await _subject
            .FetchPayloadAsync(
                new Uri("http://jackett:9117/dl/example/?jackett_apikey=&path=abc"),
                _settings,
                CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(response!.StatusCode, Is.EqualTo(expected));
    }

    [TestCase(HttpStatusCode.Unauthorized, "The server rejected the API key.")]
    [TestCase(
        HttpStatusCode.NotFound,
        "The server could not download the release (HTTP 404). Check the indexer in Jackett or Prowlarr.")]
    [TestCase(
        HttpStatusCode.Gone,
        "The server could not download the release (HTTP 410). Check the indexer in Jackett or Prowlarr.")]
    [TestCase(
        HttpStatusCode.TooManyRequests,
        "The server could not download the release (HTTP 429). Check the indexer in Jackett or Prowlarr.")]
    public void FetchPayloadAsync_ExplainsTheFailure_WhenTheServerCannotDownload(
        HttpStatusCode status,
        string expectedMessage)
    {
        // Arrange
        _http.When("http://jackett:9117/dl/example/").Respond(status);

        // Act
        var fetch = () => _subject.FetchPayloadAsync(
            new Uri("http://jackett:9117/dl/example/?jackett_apikey=&path=abc"),
            _settings,
            CancellationToken.None);

        // Assert
        Assert.That(
            fetch,
            Throws.InstanceOf<HttpRequestException>().With.Message.EqualTo(expectedMessage));
    }

    [Test]
    public void FetchPayloadAsync_Throws_WhenTheServerReturnsAWebPage()
    {
        // Arrange
        _http.When("http://jackett:9117/dl/example/").Respond("text/html", "<html><body>Sign in</body></html>");

        // Act
        var fetch = () => _subject.FetchPayloadAsync(
            new Uri("http://jackett:9117/dl/example/?jackett_apikey=&path=abc"),
            _settings,
            CancellationToken.None);

        // Assert
        Assert.That(
            fetch,
            Throws.InvalidOperationException.With.Message.EqualTo(
                "The download returned a web page. Allow the download address without a sign-in, " +
                "or check the indexer in Jackett or Prowlarr."));
    }

    [TestCase("http://other:9117/dl/example/?jackett_apikey=&path=abc", "http://other:9117")]
    [TestCase("https://jackett:9117/dl/example/?jackett_apikey=&path=abc", "https://jackett:9117")]
    [TestCase("http://jackett:9118/1/download?apikey=&link=abc", "http://jackett:9118")]
    public void FetchPayloadAsync_NamesTheOtherAddress_WhenTheLinkNeedsTheKey(string stored, string address)
    {
        // Act
        var fetch = () => _subject.FetchPayloadAsync(new Uri(stored), _settings, CancellationToken.None);

        // Assert
        Assert.That(
            fetch,
            Throws.InvalidOperationException.With.Message.EqualTo(
                $"The download link uses the address {address}, but the feed URL does not. Search again. " +
                "If the address stays the same, use it in the feed URL."));
    }

    [Test]
    public async Task FetchPayloadAsync_LeavesTheLinkToTheDownloadClient_WhenItNeedsNoKey()
    {
        // Act
        var response = await _subject
            .FetchPayloadAsync(new Uri("https://tracker.example/file.torrent"), _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(response, Is.Null);
    }

    [Test]
    public void FetchPayloadAsync_KeepsTheKey_WhenASignInPageAsksForTheLink()
    {
        // Arrange
        _http.When("http://jackett:9117/dl/example/").Respond(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
            redirect.Headers.Location = new Uri(
                "https://auth.example/?rd=http%3A%2F%2Fjackett%3A9117%2Fdl%2Fexample%2F%3Fjackett_apikey%3Dsecret");
            return redirect;
        });
        var signIn = _http.When("https://auth.example/").Respond("text/html", "<html></html>");

        // Act
        var fetch = () => _subject.FetchPayloadAsync(
            new Uri("http://jackett:9117/dl/example/?jackett_apikey=&path=abc"),
            _settings,
            CancellationToken.None);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                fetch,
                Throws.InvalidOperationException.With.Message.EqualTo(
                    "The server redirects the download to https://auth.example. " +
                    "Allow the download address without a sign-in."));
            Assert.That(_http.GetMatchCount(signIn), Is.Zero);
        }
    }

    [TestCase(HttpStatusCode.OK, "<rss><channel /></rss>", true, "Connected to Jackett")]
    [TestCase(HttpStatusCode.OK, "<error code=\"300\" description=\"No results\" />", true, "Connected to Jackett")]
    [TestCase(
        HttpStatusCode.OK,
        "<error code=\"100\" description=\"Invalid API Key\" />",
        false,
        "The server rejected the API key.")]
    [TestCase(
        HttpStatusCode.OK,
        "<error code=\"201\" description=\"Indexer is not supported\" />",
        false,
        "The server does not have this indexer, or it is not configured.")]
    [TestCase(
        HttpStatusCode.TooManyRequests,
        "<error code=\"429\" />",
        false,
        "The server could not search this indexer. Check the indexer in Jackett or Prowlarr.")]
    [TestCase(
        HttpStatusCode.MovedPermanently,
        "",
        false,
        "The server redirects to another address. Use the final address of the feed, with http or https as needed.")]
    [TestCase(
        HttpStatusCode.OK,
        "<rss><channel><item><enclosure type=\"application/x-nzb\" /></item></channel></rss>",
        false,
        "This is a Usenet feed. Use the feed of a torrent indexer.")]
    [TestCase(HttpStatusCode.Unauthorized, "", false, "The server rejected the API key.")]
    [TestCase(HttpStatusCode.NotFound, "", false, "The server has no feed at this URL.")]
    [TestCase(
        HttpStatusCode.OK,
        "<html><body>Login</body></html>",
        false,
        "The address did not return a Torznab feed. Copy the feed URL from Jackett or Prowlarr.")]
    [TestCase(
        HttpStatusCode.OK,
        "Login",
        false,
        "The address did not return a Torznab feed. Copy the feed URL from Jackett or Prowlarr.")]
    [TestCase(
        HttpStatusCode.BadRequest,
        "<error code=\"900\" />",
        false,
        "The server could not search this indexer. Check the indexer in Jackett or Prowlarr.")]
    public async Task TestConnectionAsync_ExplainsTheResult_WhenTheServerAnswers(
        HttpStatusCode status,
        string body,
        bool expectedSuccess,
        string expectedMessage)
    {
        // Arrange
        _http.When(Feed).WithExactQueryString("t=search&limit=1&apikey=secret")
            .Respond(status, "application/xml", body);

        // Act
        var result = await _subject.TestConnectionAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.EqualTo(expectedSuccess));
            Assert.That(result.Message, Is.EqualTo(expectedMessage));
        }
    }

    [TestCase(HttpRequestError.ConnectionError, "The server is not reachable.")]
    [TestCase(
        HttpRequestError.SecureConnectionError,
        "The secure connection failed. Check the certificate, or use http.")]
    public async Task TestConnectionAsync_ReportsATemporaryFailure_WhenItCannotConnect(
        HttpRequestError error,
        string expectedMessage)
    {
        // Arrange
        _http.When(Feed).WithQueryString("t", "search").Throw(new HttpRequestException(error, "Failed"));

        // Act
        var result = await _subject.TestConnectionAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Message, Is.EqualTo(expectedMessage));
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Transient));
        }
    }

    [Test]
    public async Task TestConnectionAsync_PointsToTheServer_WhenItDoesNotAnswerInTime()
    {
        // Arrange
        _http.When(Feed).WithQueryString("t", "search").Throw(new TaskCanceledException("The request timed out."));

        // Act
        var result = await _subject.TestConnectionAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(
            result.Message,
            Is.EqualTo(
                "The server did not answer in time. Test the indexer in Jackett or Prowlarr."));
    }

    [TestCase("", false)]
    [TestCase("jackett:9117", false)]
    [TestCase("ftp://jackett/feed", false)]
    [TestCase("http://user:password@jackett/feed", false)]
    [TestCase("http://jackett:9117/feed?apikey=secret", false)]
    [TestCase("http://jackett:9117/api/v2.0/indexers/all/results/torznab/", false)]
    [TestCase("http://jackett:9117/api/v2.0/indexers/tag:movies/results/torznab/", false)]
    [TestCase("http://jackett:9117/api/v2.0/indexers/example/results/torznab/", true)]
    [TestCase("http://prowlarr:9696/1/api", true)]
    public async Task ValidateSettingsAsync_ChecksTheFeedUrl_WhenItIsSaved(string url, bool expected)
    {
        // Arrange
        _settings["baseUrl"] = url;

        // Act
        var result = await _subject.ValidateSettingsAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(result.IsValid, Is.EqualTo(expected));
    }

    [Test]
    public async Task SearchAsync_SendsNoKey_WhenNoneIsConfigured()
    {
        // Arrange
        _settings["baseUrl"] = "https://tracker.example/api.php";
        _settings.Remove("apiKey");
        _http.When("https://tracker.example/api.php").WithExactQueryString("t=caps")
            .Respond("application/xml", Capabilities);
        var search = _http.When("https://tracker.example/api.php").WithExactQueryString("t=search&q=Example&limit=20")
            .Respond("application/rss+xml", Results);

        // Act
        await _subject
            .SearchAsync(new ReleaseSearchRequest { Title = "Example" }, _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(_http.GetMatchCount(search), Is.EqualTo(1));
    }
}
