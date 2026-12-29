using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

using Magpie.Extensions.Newznab;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Newznab;

[TestFixture]
public class NewznabXmlParserTests
{
    private const string ErrorXml100 = @"<?xml version=""1.0"" encoding=""utf-8""?>
<error code=""100"" description=""Incorrect user credentials"" />";

    private const string ErrorXml300 = @"<?xml version=""1.0"" encoding=""utf-8""?>
<error code=""300"" description=""No such item"" />";

    private const string ErrorXml500 = @"<?xml version=""1.0"" encoding=""utf-8""?>
<error code=""500"" description=""Request limit reached"" />";

    private const string ValidCapsXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<caps>
  <server version=""1.0"" title=""NZBGeek"" />
  <limits max=""100"" default=""100""/>
  <searching>
    <search available=""yes"" supportedParams=""q""/>
    <tv-search available=""yes"" supportedParams=""q,rid,tvdbid,season,ep""/>
    <movie-search available=""yes"" supportedParams=""q,imdbid""/>
  </searching>
  <categories>
    <category id=""2000"" name=""Movies""/>
    <category id=""5000"" name=""TV""/>
  </categories>
</caps>";

    private const string ValidRssXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<rss version=""2.0"" xmlns:newznab=""http://www.newznab.com/DTD/2010/feeds/attributes/"">
  <channel>
    <title>NZB Index</title>
    <item>
      <title>Example.Movie.2024.1080p</title>
      <guid isPermaLink=""false"">guid-abc-123</guid>
      <link>https://indexer.example.com/get/guid-abc-123.nzb?apikey=secret-key</link>
      <pubDate>Mon, 02 Nov 2026 01:00:00 +0000</pubDate>
      <category>Movies &gt; HD</category>
      <enclosure url=""https://indexer.example.com/get/guid-abc-123.nzb?apikey=secret-key"" length=""2147483648"" type=""application/x-nzb"" />
      <newznab:attr name=""size"" value=""2147483648"" />
      <newznab:attr name=""category"" value=""2040"" />
      <newznab:attr name=""imdb"" value=""tt1234567"" />
      <newznab:attr name=""tmdb"" value=""98765"" />
      <newznab:attr name=""grabs"" value=""42"" />
      <newznab:attr name=""files"" value=""1"" />
      <newznab:attr name=""language"" value=""English"" />
    </item>
  </channel>
</rss>";

    [Test]
    public void TryDetectError_ReturnsTrue_WhenErrorElementPresent()
    {
        // Arrange
        var doc = XDocument.Parse(ErrorXml100);

        // Act
        var detected = NewznabXmlParser.TryDetectError(doc, out var error);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(detected, Is.True);
            Assert.That(error, Is.Not.Null);
            Assert.That(error!.Code, Is.EqualTo(100));
            Assert.That(error.Description, Is.EqualTo("Incorrect user credentials"));
        }
    }

    [Test]
    public void TryDetectError_ReturnsFalse_WhenNoErrorMessage()
    {
        // Arrange
        var doc = XDocument.Parse(ValidCapsXml);

        // Act
        var detected = NewznabXmlParser.TryDetectError(doc, out var error);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(detected, Is.False);
            Assert.That(error, Is.Null);
        }
    }

    [Test]
    public void ParseCapabilities_ExtractsTitleAndSearchModes_WhenValidCapsXml()
    {
        // Arrange
        var doc = XDocument.Parse(ValidCapsXml);

        // Act
        var caps = NewznabXmlParser.ParseCapabilities(doc);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.ServerTitle, Is.EqualTo("NZBGeek"));
            Assert.That(caps.SearchParameters.Keys, Does.Contain("search"));
            Assert.That(caps.SearchParameters.Keys, Does.Contain("tv-search"));
            Assert.That(caps.SearchParameters.Keys, Does.Contain("movie-search"));
        }
    }

    [Test]
    public void ParseCapabilities_ThrowsNewznabException_WhenErrorXmlProvided()
    {
        // Arrange
        var doc = XDocument.Parse(ErrorXml100);

        // Act & Assert
        Assert.Throws<NewznabException>(() => NewznabXmlParser.ParseCapabilities(doc));
    }

    [Test]
    public void ParseCapabilities_ThrowsFormatException_WhenInvalidRootElement()
    {
        // Arrange
        var doc = XDocument.Parse("<invalidRoot></invalidRoot>");

        // Act & Assert
        Assert.Throws<FormatException>(() => NewznabXmlParser.ParseCapabilities(doc));
    }

    [Test]
    public void ParseReleases_ReturnsEmpty_WhenError300Returned()
    {
        // Arrange
        var doc = XDocument.Parse(ErrorXml300);

        // Act
        var releases = NewznabXmlParser.ParseReleases(doc);

        // Assert
        Assert.That(releases, Is.Empty);
    }

    [Test]
    public void ParseReleases_ThrowsNewznabAuthenticationException_WhenErrorCode100Returned()
    {
        // Arrange
        var doc = XDocument.Parse(ErrorXml100);

        // Act & Assert
        Assert.Throws<NewznabAuthenticationException>(() => NewznabXmlParser.ParseReleases(doc));
    }

    [Test]
    public void ParseReleases_ThrowsNewznabException_WhenErrorCode500Returned()
    {
        // Arrange
        var doc = XDocument.Parse(ErrorXml500);

        // Act & Assert
        Assert.Throws<NewznabException>(() => NewznabXmlParser.ParseReleases(doc));
    }

    [Test]
    public void ParseReleases_ExtractsReleases_WhenValidRssFeed()
    {
        // Arrange
        var doc = XDocument.Parse(ValidRssXml);

        // Act
        var releases = NewznabXmlParser.ParseReleases(doc);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(releases, Has.Count.EqualTo(1));
            var release = releases[0];
            Assert.That(release.Title, Is.EqualTo("Example.Movie.2024.1080p"));
            Assert.That(release.Protocol, Is.EqualTo("usenet"));
            Assert.That(release.ExternalId, Is.EqualTo("guid-abc-123"));
            Assert.That(
                release.InfoUrl,
                Is.EqualTo(new Uri("https://indexer.example.com/get/guid-abc-123.nzb?apikey=")));
            Assert.That(release.Size, Is.EqualTo(2147483648L));
            Assert.That(release.Categories, Does.Contain("2040"));
            Assert.That(release.Categories, Does.Contain("Movies > HD"));
            Assert.That(release.Languages, Does.Contain("English"));
            Assert.That(release.IdentityKeys, Is.Empty);
            Assert.That(release.ExternalIds.Any(e => e.Source == "imdb" && e.Value == "tt1234567"), Is.True);
            Assert.That(release.ExternalIds.Any(e => e.Source == "tmdb" && e.Value == "98765"), Is.True);
            Assert.That(release.Properties, Does.Contain("\"grabs\":42"));
        }
    }

    [TestCase("")]
    [TestCase("<pubDate>invalid</pubDate><attr name='usenetdate' value='invalid'/>")]
    public void ParseReleases_LeavesPublishDateUnknown_WhenNoDateIsUsable(string dates)
    {
        // Arrange
        var document = XDocument.Parse($"""
            <rss><channel><item>
              <title>Example</title>
              {dates}
              <link>https://indexer.test/123.nzb</link>
            </item></channel></rss>
            """);

        // Act
        var release = NewznabXmlParser.ParseReleases(document).Single();

        // Assert
        Assert.That(release.PublishDate, Is.EqualTo(DateTime.MinValue));
    }

    [TestCase("", "42", "old", "url:uq051VnBn74FPp8zujigreEFIUMFIRt4F8YiyYr3X6Y=")]
    [TestCase("<guid> </guid>", "42", "new", "url:uq051VnBn74FPp8zujigreEFIUMFIRt4F8YiyYr3X6Y=")]
    [TestCase("", "43", "old", "url:ZTedZiFWH4MT/nMMJhVtYkQWzO9vykQgCQNW8J7yCHk=")]
    [TestCase("<guid> </guid><attr name='guid' value='123'/>", "42", "new", "123")]
    public void ParseReleases_UsesStableLocalId_WhenGuidIsMissingOrBlank(
        string guid,
        string id,
        string apiKey,
        string expected)
    {
        // Arrange
        var document = XDocument.Parse($"""
            <rss><channel><item>
              <title>Example</title>
              {guid}
              <link>https://indexer.test/api?t=get&amp;id={id}&amp;apikey={apiKey}</link>
            </item></channel></rss>
            """);

        // Act
        var release = NewznabXmlParser.ParseReleases(document).Single();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(release.ExternalId, Is.EqualTo(expected));
            Assert.That(release.IdentityKeys, Is.Empty);
        }
    }

    [TestCase("/api?t=get&amp;id=42&amp;apikey=old", "url:uq051VnBn74FPp8zujigreEFIUMFIRt4F8YiyYr3X6Y=")]
    [TestCase("api?t=get&amp;id=42&amp;apikey=new", "url:uq051VnBn74FPp8zujigreEFIUMFIRt4F8YiyYr3X6Y=")]
    [TestCase("//indexer.test/api?t=get&amp;id=42&amp;apikey=new", "url:uq051VnBn74FPp8zujigreEFIUMFIRt4F8YiyYr3X6Y=")]
    [TestCase("/rss/nzb/42&amp;i=7&amp;r=old", "url:damJhF3tbwFbe/2ALAYoMP4g+PTct5g0FZpnBlrYJc8=")]
    [TestCase("/rss/nzb/42?i=7&amp;r=new", "url:damJhF3tbwFbe/2ALAYoMP4g+PTct5g0FZpnBlrYJc8=")]
    public void ParseReleases_UsesStableLocalId_WhenRelativeGuidContainsCredentials(string guid, string expected)
    {
        // Arrange
        var document = XDocument.Parse($"""
            <rss><channel><item>
              <title>Example</title>
              <guid isPermaLink="false">{guid}</guid>
              <enclosure url="https://indexer.test/payload.nzb"/>
            </item></channel></rss>
            """);

        // Act
        var release = NewznabXmlParser.ParseReleases(document).Single();

        // Assert
        Assert.That(release.ExternalId, Is.EqualTo(expected));
    }

    [TestCase("api?t=get&amp;id=42&amp;apikey=old", "https://indexer.test/api?t=get&id=42&apikey=")]
    [TestCase("details/42", "https://downloads.test/file.nzb?apikey=")]
    public void ParseReleases_PrefersLocalDownloadOnly_WhenEnclosureUsesAnotherHost(string link, string expected)
    {
        // Arrange
        var document = XDocument.Parse($"""
            <rss><channel><item>
              <title>Example</title>
              <enclosure url="https://downloads.test/file.nzb?apikey=old"/>
              <link>https://indexer.test/{link}</link>
            </item></channel></rss>
            """);
        var settings = NewznabSettings.Parse(new Dictionary<string, string>
        {
            ["baseUrl"] = "https://indexer.test",
            ["apiKey"] = "secret"
        });

        // Act
        var release = NewznabXmlParser.ParseReleases(document, settings).Single();

        // Assert
        Assert.That(release.InfoUrl, Is.EqualTo(new Uri(expected)));
    }

    [TestCase("")]
    [TestCase("invalid")]
    [TestCase("ftp://example.com/123")]
    public void ParseReleases_UsesLink_WhenEnclosureHasNoValidUrl(string url)
    {
        // Arrange
        var document = XDocument.Parse($"""
            <rss><channel><item>
              <title>Example</title>
              <enclosure url="{url}"/>
              <link>https://indexer.test/api?t=get&amp;id=42&amp;apikey=old</link>
            </item></channel></rss>
            """);

        // Act
        var release = NewznabXmlParser.ParseReleases(document).Single();

        // Assert
        Assert.That(release.InfoUrl, Is.EqualTo(new Uri("https://indexer.test/api?t=get&id=42&apikey=")));
    }

    [Test]
    public void ParseReleases_SkipsItem_WhenNoPayloadUrlIsUsable()
    {
        // Arrange
        var document = XDocument.Parse("""
            <rss><channel><item>
              <title>Example</title>
              <link>invalid</link>
            </item></channel></rss>
            """);

        // Act
        var releases = NewznabXmlParser.ParseReleases(document);

        // Assert
        Assert.That(releases, Is.Empty);
    }

    [TestCase("https://example.com/get/1.nzb?apikey=abc", "https://example.com/get/1.nzb?apikey=")]
    [TestCase("https://example.com/get/1.nzb?id=1&apikey=abc", "https://example.com/get/1.nzb?id=1&apikey=")]
    [TestCase("https://example.com/get/1.nzb?apikey=abc&id=1", "https://example.com/get/1.nzb?id=1&apikey=")]
    [TestCase("https://example.com/get/1.nzb", "https://example.com/get/1.nzb")]
    public void StripApiKey_EmptiesApiKeyParam_WhenQueryContainsApiKey(string input, string expected)
    {
        // Arrange
        var inputUri = new Uri(input);

        // Act
        var stripped = NewznabXmlParser.StripApiKey(inputUri);

        // Assert
        Assert.That(stripped.ToString(), Is.EqualTo(expected));
    }
}
