using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using Magpie.Extensions.Newznab;
using Magpie.Models;

using Microsoft.Extensions.Logging.Abstractions;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Newznab;

[TestFixture]
public sealed class NewznabClientTests
{
    private const string Endpoint = "https://indexer.test/api";

    private const string Caps = """
        <caps><searching>
          <search available="yes" supportedParams="q"/>
          <tv-search available="no"/>
        </searching></caps>
        """;

    private const string Feed = """
        <rss><channel>
          <item><title>First</title><link>https://indexer.test/first.nzb</link></item>
          <item><title>Second</title><link>https://indexer.test/second.nzb</link></item>
        </channel></rss>
        """;

    private readonly Dictionary<string, string> _settings = new()
    {
        ["apiKey"] = "secret",
    };

    private MockHttpMessageHandler _handler = null!;
    private HttpClient _http = null!;
    private NewznabIndexerIntegration _integration = null!;

    [SetUp]
    public void SetUp()
    {
        _handler = new MockHttpMessageHandler();
        _http = _handler.ToHttpClient();
        _integration = new NewznabIndexerIntegration(
            new NewznabPreset("test", "Test", "https://indexer.test"),
            new NewznabClient(_http),
            NullLogger<NewznabIndexerIntegration>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _handler.Dispose();
    }

    [Test]
    public async Task TestConnectionAsync_NamesTorznab_WhenFeedBelongsToATorrentIndexer()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", Caps);
        _handler.Expect(Endpoint).WithQueryString("t=search").Respond("text/xml", """
            <rss><channel><item><title>Example</title>
              <enclosure url="https://indexer.test/1.torrent" type="application/x-bittorrent"/>
            </item></channel></rss>
            """);

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Does.Contain("Torznab"));
        }
    }

    [Test]
    public async Task TestConnectionAsync_KeepsTheKey_WhenServerRedirectsToASignInPage()
    {
        // Arrange
        _handler.Expect(Endpoint).Respond(
            HttpStatusCode.Redirect,
            [new("Location", "https://login.test/?rd=https%3A%2F%2Findexer.test%2Fapi%3Fapikey%3Dsecret")],
            new StringContent(string.Empty));
        var login = _handler.When("https://login.test/*").Respond("text/html", "Sign in");

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_handler.GetMatchCount(login), Is.Zero);
            Assert.That(result.Message, Does.Contain("https://login.test"));
        }
    }

    [Test]
    public async Task FetchPayloadAsync_FollowsTheRedirect_WhenServerLinksToTheIndexer()
    {
        // Arrange
        _handler.Expect("https://indexer.test/1/download").Respond(
            HttpStatusCode.MovedPermanently,
            [new("Location", "https://site.test/get/1.nzb?apikey=other")],
            new StringContent(string.Empty));
        _handler.Expect("https://site.test/get/1.nzb").Respond("application/x-nzb", "<nzb/>");

        // Act
        using var response = await _integration.FetchPayloadAsync(
            new Uri("https://indexer.test/1/download?apikey="),
            _settings).ConfigureAwait(false);

        // Assert
        Assert.That(response!.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [TestCase(HttpStatusCode.NotFound, "API path")]
    [TestCase(HttpStatusCode.Gone, "disabled")]
    public async Task TestConnectionAsync_NamesTheCause_WhenServerRejectsTheRequest(
        HttpStatusCode status,
        string expected)
    {
        // Arrange
        _handler.Expect(Endpoint).Respond(status);

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        Assert.That(result.Message, Does.Contain(expected));
    }

    [Test]
    public async Task TestConnectionAsync_RejectsInvalidKey_WhenCapabilitiesArePublic()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", Caps);
        _handler.Expect(Endpoint).WithQueryString("t=search&apikey=secret&limit=1")
            .Respond("text/xml", """<error code="100" description="Bad key"/>""");

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Auth));
    }

    [TestCase("""<tv-search available="yes" supportedParams="tvrageid"/>""", "tvsearch")]
    [TestCase("""<search available="no"/><movie-search available="yes" supportedParams="q"/>""", "movie")]
    [TestCase("""<search available="yes" supportedParams="year"/><tv-search available="yes"/>""", "tvsearch")]
    [TestCase(
        """<search available="yes" supportedParams="year"/><movie-search available="yes" supportedParams="imdbid"/>""",
        "movie")]
    public async Task TestConnectionAsync_ProbesAvailableMode_WhenGenericKeywordsAreUnavailable(
        string modes,
        string type)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps")
            .Respond("text/xml", $"<caps><searching>{modes}</searching></caps>");
        _handler.Expect(Endpoint).WithQueryString($"t={type}&apikey=secret&limit=1").Respond("text/xml", Feed);

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        Assert.That(result.Success, Is.True);
        _handler.VerifyNoOutstandingExpectation();
    }

    [TestCase("""<movie-search available="yes" supportedParams="tvdbid"/>""")]
    [TestCase("""<search available="no"/>""")]
    [TestCase("""<search available="yes" supportedParams="year"/>""")]
    public async Task TestConnectionAsync_ReportsFailure_WhenNoSearchIsUsable(string modes)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps")
            .Respond("text/xml", $"<caps><searching>{modes}</searching></caps>");

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Fatal));
    }

    [TestCase("""<search available="no"/>""", "tv")]
    [TestCase("""<search available="yes" supportedParams="year"/>""", "movies")]
    [TestCase("""<search available="yes" supportedParams="year"/>""", "")]
    public async Task SearchAsync_SkipsKeywordQuery_WhenGenericSearchCannotServeIt(string generic, string category)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps")
            .Respond("text/xml", $"<caps><searching>{generic}</searching></caps>");
        var request = new ReleaseSearchRequest { Title = "Example", Categories = [category] };

        // Act
        var releases = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(releases, Is.Empty);
        _handler.VerifyNoOutstandingExpectation();
    }

    [TestCase("q", "q=Example")]
    [TestCase("q,year", "year=2024&q=Example")]
    public async Task SearchAsync_UsesOnlyAdvertisedMovieParameters_WhenRequestHasYear(
        string parameters,
        string expected)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", $"""
            <caps><searching><movie-search available="yes" supportedParams="{parameters}"/></searching></caps>
            """);
        _handler.Expect(Endpoint)
            .WithExactQueryString($"apikey=secret&extended=1&t=movie&{expected}&cat=2000&limit=20")
            .Respond("text/xml", Feed);
        var request = new ReleaseSearchRequest { Title = "Example", Categories = ["movies"], Year = 2024 };

        // Act
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        _handler.VerifyNoOutstandingExpectation();
    }

    [Test]
    public async Task SearchAsync_UsesAccountLimits_WhenAccountsShareAnEndpoint()
    {
        // Arrange
        var otherSettings = new Dictionary<string, string> { ["apiKey"] = "other" };
        var request = new ReleaseSearchRequest { Title = "Example" };
        _handler.Expect(Endpoint).WithQueryString("t=caps&apikey=secret")
            .Respond("text/xml", """<caps><limits max="5"/></caps>""");
        _handler.Expect(Endpoint).WithQueryString("t=search&apikey=secret&limit=5").Respond("text/xml", Feed);
        _handler.Expect(Endpoint).WithQueryString("t=caps&apikey=other")
            .Respond("text/xml", """<caps><limits max="10"/></caps>""");
        _handler.Expect(Endpoint).WithQueryString("t=search&apikey=other&limit=10").Respond("text/xml", Feed);
        _handler.Expect(Endpoint).WithQueryString("t=search&apikey=secret&limit=5").Respond("text/xml", Feed);

        // Act
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);
        await _integration.SearchAsync(request, otherSettings, default).ConfigureAwait(false);
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        _handler.VerifyNoOutstandingExpectation();
    }

    [TestCase("rid", "rid")]
    [TestCase("rid", "rageid")]
    [TestCase("tvrageid", "tvrageid")]
    public async Task SearchAsync_UsesAdvertisedParameterAndFiltersConflicts_WhenSearchingByTvRageId(
        string parameter,
        string attribute)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", $"""
            <caps><searching><tv-search available="yes" supportedParams="{parameter}"/></searching></caps>
            """);
        _handler.Expect(Endpoint).WithQueryString($"t=tvsearch&{parameter}=42").Respond("text/xml", $"""
            <rss><channel>
              <item><title>Other</title><link>https://indexer.test/1</link>
                <attr name="{attribute}" value="41"/></item>
              <item><title>Match</title><link>https://indexer.test/2</link>
                <attr name="{attribute}" value="42"/></item>
            </channel></rss>
            """);
        var request = new ReleaseSearchRequest
        {
            IdSearchParameter = "tvrageid",
            IdSearchLevelSlug = "show",
            IdSearchValue = "42"
        };

        // Act
        var releases = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(releases.Single().Title, Is.EqualTo("Match"));
    }

    [Test]
    public async Task SearchAsync_FiltersBeforeLimiting_WhenFeedReturnsAConflictingMovieId()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", """
            <caps><searching><movie-search available="yes" supportedParams="imdbid"/></searching></caps>
            """);
        _handler.Expect(Endpoint).WithQueryString("t=movie&imdbid=0123456").Respond("text/xml", """
            <rss><channel>
              <item><title>Other</title><link>https://indexer.test/1</link>
                <attr name="imdbid" value="tt9999999"/></item>
              <item><title>Match</title><link>https://indexer.test/2</link>
                <attr name="imdbid" value="123456"/></item>
            </channel></rss>
            """);
        var request = new ReleaseSearchRequest
        {
            IdSearchParameter = "imdbid",
            IdSearchValue = "tt0123456",
            MaximumResults = 1
        };

        // Act
        var releases = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(releases.Single().Title, Is.EqualTo("Match"));
    }

    [Test]
    public async Task SearchAsync_ReturnsOnlyRequestedReleases_WhenFeedExceedsLimit()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", Caps);
        _handler.Expect(Endpoint).WithQueryString("t=search&limit=1").Respond("text/xml", Feed);
        var request = new ReleaseSearchRequest { Title = "Example", MaximumResults = 1 };

        // Act
        var releases = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(releases.Select(release => release.Title), Is.EqualTo(["First"]));
    }

    [Test]
    public async Task SearchAsync_SkipsSearch_WhenNoResultsRequested()
    {
        // Arrange
        var request = new ReleaseSearchRequest { Title = "Example", MaximumResults = 0 };

        // Act
        var releases = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(releases, Is.Empty);
    }

    [TestCase(null)]
    [TestCase(" ")]
    public async Task SearchAsync_SkipsKeywordSearch_WhenExplicitIdHasNoValue(string? value)
    {
        // Arrange
        _handler.When(Endpoint).WithQueryString("t=caps").Respond("text/xml", Caps);
        _handler.When(Endpoint).WithQueryString("t=search").Respond("text/xml", Feed);
        var request = new ReleaseSearchRequest
        {
            Title = "Example",
            IdSearchParameter = "imdbid",
            IdSearchValue = value,
            IdSearchSource = "imdb",
            IdSearchIdentityValue = "tt1234567",
        };

        // Act
        var releases = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(releases, Is.Empty);
    }

    [Test]
    public async Task SearchAsync_UsesKeywordSearch_WhenTvSearchIsUnavailable()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", Caps);
        _handler.Expect(Endpoint).WithQueryString("t=search&apikey=secret&cat=5000&q=Example")
            .Respond("text/xml", "<rss><channel/></rss>");

        // Act
        var result = await _integration.SearchAsync(
            new ReleaseSearchRequest { Title = "Example", Categories = ["tv"] },
            _settings,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.Empty);
        _handler.VerifyNoOutstandingExpectation();
    }

    [TestCase("Example Season 2", null, "season,ep", "t=tvsearch&q=Example&season=2")]
    [TestCase("Example S02E05", "5", "season,ep", "t=tvsearch&q=Example&season=2&ep=5")]
    [TestCase("Example Season 2", null, "", "t=search&q=Example S02")]
    [TestCase("Season 2", null, "season,ep", "t=tvsearch&q=Season 2&season=2")]
    [TestCase("Example S00E05", "5", "season,ep", "t=tvsearch&q=Example&season=00&ep=5", "0")]
    public async Task SearchAsync_NamesTheSeasonOnce_WhenItSearchesByTitle(
        string title,
        string? episode,
        string parameters,
        string query,
        string season = "2")
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", $"""
            <caps><searching>
              <search available="yes" supportedParams="q"/>
              <tv-search available="yes" supportedParams="q,{parameters}"/>
            </searching></caps>
            """);
        _handler.Expect(Endpoint).WithExactQueryString($"apikey=secret&extended=1&{query}&limit=20")
            .Respond("text/xml", "<rss><channel/></rss>");
        var criteria = new Dictionary<string, IReadOnlyList<string>> { ["season"] = [season] };
        if (episode is not null)
        {
            criteria["episode"] = [episode];
        }

        var request = new ReleaseSearchRequest { Title = title, Criteria = criteria, MaximumResults = 20 };

        // Act
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        _handler.VerifyNoOutstandingExpectation();
    }

    [TestCase("Example", "Example S02E05")]
    [TestCase("Example S02E05", "Example S02E05")]
    public async Task SearchAsync_KeepsTheEpisodeInTheKeyword_WhenTvSearchIsUnavailable(
        string title,
        string expected)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", Caps);
        _handler.Expect(Endpoint).WithQueryString("t", "search").WithQueryString("q", expected)
            .Respond("text/xml", "<rss><channel/></rss>");
        var request = new ReleaseSearchRequest
        {
            Title = title,
            Criteria = new Dictionary<string, IReadOnlyList<string>>
            {
                ["season"] = ["2"],
                ["episode"] = ["5"]
            }
        };

        // Act
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        _handler.VerifyNoOutstandingExpectation();
    }

    [Test]
    public async Task FetchPayloadAsync_UsesOnlyCurrentCredential_WhenFeedHasAnRKey()
    {
        // Arrange
        var document = XDocument.Parse("""
            <rss><channel><item>
            <title>Example</title>
            <guid>https://indexer.test/details?id=123&amp;apikey=old</guid>
            <enclosure url="https://indexer.test/nzb?id=123&amp;i=7&amp;r=old"/>
            </item></channel></rss>
            """);
        var release = NewznabXmlParser.ParseReleases(document).Single();
        _handler.Expect("https://indexer.test/nzb")
            .WithQueryString("id=123&i=7&r=secret")
            .Respond("application/x-nzb", "<nzb/>");

        // Act
        using var response = await _integration.FetchPayloadAsync(release.InfoUrl!, _settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(release.ExternalId, Does.Not.Contain("old"));
            Assert.That(release.InfoUrl!.Query, Does.Not.Contain("old"));
            Assert.That(response, Is.Not.Null);
        }
    }

    [Test]
    public async Task FetchPayloadAsync_UsesApiQuery_WhenFeedUsesRssDownloadPath()
    {
        // Arrange
        var document = XDocument.Parse("""
            <rss><channel><item>
            <title>Example</title>
            <guid>https://indexer.test/rss/nzb/123&amp;i=7&amp;r=old</guid>
            <enclosure url="https://indexer.test/rss/nzb/123&amp;i=7&amp;r=old"/>
            </item></channel></rss>
            """);
        var release = NewznabXmlParser.ParseReleases(document).Single();
        _handler.Expect(Endpoint)
            .WithExactQueryString("t=get&id=123&apikey=secret")
            .Respond("application/x-nzb", "<nzb/>");

        // Act
        using var response = await _integration.FetchPayloadAsync(release.InfoUrl!, _settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(release.ExternalId, Does.Not.Contain("old"));
            Assert.That(release.InfoUrl!.AbsoluteUri, Does.Not.Contain("old"));
            Assert.That(response, Is.Not.Null);
        }
    }

    [TestCase("http://indexer.test/get/1.nzb&amp;i=7&amp;r=secret", "https://indexer.test/get/1.nzb?i=7&r=secret")]
    [TestCase("https://site.test/get/1.nzb?apikey=secret", "https://site.test/get/1.nzb?apikey=secret")]
    [TestCase("http://site.test/get/1.nzb&amp;i=7&amp;r=secret", "https://site.test/get/1.nzb?i=7&r=secret")]
    [TestCase("https://site.test/fetch/42/secret", "https://site.test/fetch/42/secret")]
    [TestCase("https://site.test/nzb/?id=1&amp;api=secret", "https://site.test/nzb/?id=1&api=secret")]
    public async Task FetchPayloadAsync_RestoresTheKey_WhenLinkBelongsToTheIndexer(string link, string expected)
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["apiKey"] = "secret",
            ["baseUrl"] = link.Contains("site.test") ? "https://api.site.test" : "https://indexer.test"
        };
        var document = XDocument.Parse($"""
            <rss><channel><item><title>Example</title><link>{link}</link></item></channel></rss>
            """);
        var release = NewznabXmlParser.ParseReleases(document, NewznabSettings.Parse(settings)).Single();
        Uri? requested = null;
        _handler.When("*").Respond(request =>
        {
            requested = request.RequestUri;
            return new StringContent("<nzb/>");
        });

        // Act
        using var response = await _integration.FetchPayloadAsync(release.InfoUrl!, settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(release.InfoUrl!.AbsoluteUri, Does.Not.Contain("secret"));
            Assert.That(requested, Is.EqualTo(new Uri(expected)));
        }
    }

    [Test]
    public void FetchPayloadAsync_NamesTheAddress_WhenLinkNeedsTheKeyElsewhere()
    {
        // Arrange
        var link = new Uri("https://another.test/get/1.nzb?apikey=");

        // Act
        var error = Assert.ThrowsAsync<InvalidOperationException>(
            () => _integration.FetchPayloadAsync(link, _settings));

        // Assert
        Assert.That(error!.Message, Does.Contain("https://another.test"));
    }

    [Test]
    public async Task SearchAsync_IncludesAudiobooks_WhenSearchingForBooks()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", """
            <caps><searching><book-search available="yes" supportedParams="q"/></searching></caps>
            """);
        _handler.Expect(Endpoint).WithQueryString("t=book&q=Example&cat=7000,3030")
            .Respond("text/xml", "<rss><channel/></rss>");
        var request = new ReleaseSearchRequest { Title = "Example", Categories = ["books"] };

        // Act
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        _handler.VerifyNoOutstandingExpectation();
    }

    [TestCase("movie-search", "imdbid", "tt1234567", "t=movie&imdbid=1234567")]
    [TestCase("tv-search", "tvdbid", "42", "t=tvsearch&tvdbid=42")]
    [TestCase("tv-search", "imdbid", "tt1234567", "t=tvsearch&imdbid=1234567")]
    [TestCase("tv-search", "tmdbid", "42", "t=tvsearch&tmdbid=42")]
    [TestCase("movie-search", "traktid", "42", "t=movie&traktid=42")]
    public async Task SearchAsync_UsesTheProviderId_WhenAnInteractiveSearchOnlySuppliesCriteria(
        string mode,
        string parameter,
        string value,
        string expected)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", $"""
            <caps><searching>
              <{mode} available="yes" supportedParams="q,{parameter}"/>
            </searching></caps>
            """);
        _handler.Expect(Endpoint)
            .WithQueryString(expected)
            .Respond("text/xml", "<rss><channel/></rss>");
        var request = new ReleaseSearchRequest
        {
            Criteria = new Dictionary<string, IReadOnlyList<string>> { [parameter] = [value] }
        };

        // Act
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        _handler.VerifyNoOutstandingExpectation();
    }

    [Test]
    public async Task SearchAsync_PreservesKeyword_WhenUserSuppliesShowIdAndSeason()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", """
            <caps><searching>
              <tv-search available="yes" supportedParams="q,tvdbid,season,ep"/>
            </searching></caps>
            """);
        _handler.Expect(Endpoint)
            .WithQueryString("t=tvsearch&q=1080p&season=2&tvdbid=42")
            .Respond("text/xml", "<rss><channel/></rss>");
        var request = new ReleaseSearchRequest
        {
            Title = "1080p",
            Criteria = new Dictionary<string, IReadOnlyList<string>>
            {
                ["tvdbid"] = ["42"],
                ["season"] = ["2"],
            },
        };

        // Act
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        _handler.VerifyNoOutstandingExpectation();
    }

    [TestCase("1080p", "apikey=secret&extended=1&t=tvsearch&q=1080p&season=2&tvdbid=42&limit=20")]
    [TestCase("Season 2", "apikey=secret&extended=1&t=tvsearch&season=2&tvdbid=42&limit=20")]
    public async Task SearchAsync_OmitsOnlySeasonLabel_WhenExplicitShowIdHasTitle(string title, string query)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", """
            <caps><searching><tv-search available="yes" supportedParams="q,tvdbid,season"/></searching></caps>
            """);
        _handler.Expect(Endpoint).WithExactQueryString(query).Respond("text/xml", "<rss><channel/></rss>");
        var request = new ReleaseSearchRequest
        {
            Title = title,
            IdSearchParameter = "tvdbid",
            IdSearchValue = "42",
            Criteria = new Dictionary<string, IReadOnlyList<string>> { ["season"] = ["2"] },
        };

        // Act
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        _handler.VerifyNoOutstandingExpectation();
    }

    [Test]
    public void SearchFacets_OffersOneEpisodeField_WhenListingTvSearchModes()
    {
        // Arrange
        string[] tvFields = ["q", "tvdbid", "season", "episode"];

        // Act
        var facets = _integration.SearchFacets;

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(facets, Has.Some.SupersetOf(tvFields));
            Assert.That(facets.SelectMany(set => set), Does.Not.Contain("ep"));
        }
    }

    [TestCase("q,tvdbid,season,ep")]
    [TestCase("tvdbid,season,ep")]
    public async Task SearchAsync_UsesShowIdAndEpisode_WhenPlannerSuppliesEpisodeCode(string parameters)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", $"""
            <caps><limits max="100"/><searching>
              <tv-search available="yes" supportedParams="{parameters}"/>
            </searching></caps>
            """);
        _handler.Expect(Endpoint)
            .WithExactQueryString("apikey=secret&extended=1&t=tvsearch&season=2&ep=5&tvdbid=42&cat=5000&limit=100")
            .Respond("text/xml", "<rss><channel/></rss>");
        var request = new ReleaseSearchRequest
        {
            Title = "S02E05",
            IdSearchParameter = "tvdbid",
            IdSearchValue = "42",
            Criteria = new Dictionary<string, IReadOnlyList<string>>
            {
                ["season"] = ["2"],
                ["episode"] = ["5"],
            },
            Categories = ["tv"],
            MaximumResults = 200,
        };

        // Act
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        _handler.VerifyNoOutstandingExpectation();
    }

    [TestCase(null, "tv")]
    [TestCase("episode", "tv")]
    [TestCase("season", "tv")]
    [TestCase("episode")]
    [TestCase("season")]
    public async Task SearchAsync_SkipsTvId_WhenPlannerDoesNotIdentifyAShow(string? level, params string[] categories)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", """
            <caps><searching>
              <movie-search available="yes" supportedParams="tmdbid"/>
              <tv-search available="yes" supportedParams="tmdbid,season,ep"/>
            </searching></caps>
            """);
        var request = new ReleaseSearchRequest
        {
            Categories = categories,
            IdSearchSource = "tmdb",
            IdSearchParameter = "tmdbid",
            IdSearchLevelSlug = level,
            IdSearchValue = "42",
        };

        // Act
        var result = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.Empty);
    }

    [TestCase("t=tvsearch&tmdbid=42&cat=5000", "tv")]
    [TestCase("t=tvsearch&tmdbid=42")]
    public async Task SearchAsync_UsesTvId_WhenPlannerIdentifiesAShow(string query, params string[] categories)
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", """
            <caps><searching>
              <movie-search available="yes" supportedParams="tmdbid"/>
              <tv-search available="yes" supportedParams="tmdbid,season,ep"/>
            </searching></caps>
            """);
        _handler.Expect(Endpoint).WithQueryString(query)
            .Respond("text/xml", "<rss><channel/></rss>");
        var request = new ReleaseSearchRequest
        {
            Categories = categories,
            IdSearchSource = "tmdb",
            IdSearchParameter = "tmdbid",
            IdSearchLevelSlug = "show",
            IdSearchValue = "42",
        };

        // Act
        await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        _handler.VerifyNoOutstandingExpectation();
    }

    [Test]
    public async Task SearchAsync_SkipsId_WhenMovieSearchOmitsItsParameters()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps")
            .Respond("text/xml", """<caps><searching><movie-search available="yes"/></searching></caps>""");
        var request = new ReleaseSearchRequest { IdSearchParameter = "imdbid", IdSearchValue = "tt1234567" };

        // Act
        var result = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.Empty);
    }

    [Test]
    public async Task TestConnectionAsync_ReportsDisabledApi_WhenErrorCodeIs910()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", Caps);
        _handler.Expect(Endpoint).WithQueryString("t=search")
            .Respond("text/xml", """<error code="910" description="API disabled"/>""");

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Fatal));
            Assert.That(result.Message, Does.Contain("API is disabled"));
        }
    }

    [TestCase("native-tabularasa", "https://www.tabula-rasa.pw/api/v1/api")]
    [TestCase("native-drunkenslug", "https://drunkenslug.com/api")]
    public void Parse_UsesProviderEndpoint_WhenPresetRequiresSpecialAddress(string provider, string endpoint)
    {
        // Arrange
        var preset = NewznabPresets.All.Single(item => item.ProviderType == provider);

        // Act
        var settings = NewznabSettings.Parse(_settings, preset);

        // Assert
        Assert.That(settings.EndpointUri.AbsoluteUri, Is.EqualTo(endpoint));
    }

    [Test]
    public async Task SearchAsync_SkipsUnsupportedId_WhenIndexerOnlyAcceptsKeywords()
    {
        // Arrange
        _handler.Expect(Endpoint).WithQueryString("t=caps").Respond("text/xml", Caps);
        var request = new ReleaseSearchRequest
        {
            IdSearchParameter = "tvdbid",
            IdSearchValue = "42",
            Categories = ["tv"],
        };

        // Act
        var result = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.Empty);
    }

    [Test]
    public void ParseReleases_RejectsInvalidFeed_WhenServerReturnsLoginPage()
    {
        // Arrange
        var document = XDocument.Parse("<html><body>Sign in</body></html>");

        // Act and Assert
        Assert.Throws<FormatException>(() => NewznabXmlParser.ParseReleases(document));
    }

    [Test]
    public void TestConnectionAsync_PropagatesCancellation_WhenCallerCancels()
    {
        // Arrange
        var token = new CancellationToken(canceled: true);

        // Act and Assert
        Assert.CatchAsync<OperationCanceledException>(() => _integration.TestConnectionAsync(_settings, token));
    }

    [TestCase("https://another.test/api")]
    [TestCase("//another.test/api")]
    [TestCase("file:///tmp/input")]
    public void Parse_RejectsInvalidPath_WhenApiPathCanChangeAuthority(string path)
    {
        // Arrange
        var settings = new Dictionary<string, string>(_settings)
        {
            ["apiPath"] = path,
            ["baseUrl"] = "https://indexer.test",
        };

        // Act and Assert
        Assert.Throws<ArgumentException>(() => NewznabSettings.Parse(settings));
    }
}
