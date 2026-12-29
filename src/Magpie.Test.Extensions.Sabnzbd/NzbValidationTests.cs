using System;
using System.Text;

using Magpie.Extensions.Sabnzbd;
using Magpie.Models;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Sabnzbd;

[TestFixture]
public sealed class NzbValidationTests
{
    private const string ValidNzb = @"<?xml version=""1.0"" encoding=""utf-8""?>
<!DOCTYPE nzb PUBLIC ""-//newzBin//DTD NZB 1.1//EN"" ""http://www.newzbin.com/DTD/nzb/nzb-1.1.dtd"">
<nzb xmlns=""http://www.newzbin.com/DTD/2003/nzb"">
  <file subject=""Test File"" date=""1600000000"">
    <segments>
      <segment bytes=""1024"" number=""1"">part1@news</segment>
    </segments>
  </file>
</nzb>";

    private const string HtmlError = @"<!DOCTYPE html>
<html>
  <head><title>Cloudflare - 403 Forbidden</title></head>
  <body>Access Denied</body>
</html>";

    private const string JsonError = @"{""status"": ""error"", ""message"": ""Unauthorized""}";

    private const string NewznabAuthError = @"<?xml version=""1.0"" encoding=""utf-8""?>
<error code=""100"" description=""Incorrect user credentials"" />";

    private const string NewznabLimitError = @"<?xml version=""1.0"" encoding=""utf-8""?>
<error code=""500"" description=""Request limit reached"" />";

    private const string NonNzbXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<root><item>Not an NZB</item></root>";

    [Test]
    public void ValidateNzbPayload_Succeeds_WhenNzbIsValid()
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes(ValidNzb);

        // Act & Assert
        Assert.DoesNotThrow(() => NzbValidation.ValidateNzbPayload(bytes, "application/x-nzb"));
    }

    [Test]
    public void ValidateNzbPayload_ThrowsRejectedException_WhenPayloadIsEmpty()
    {
        // Arrange
        var bytes = Array.Empty<byte>();

        // Act
        var ex = Assert.Throws<ReleasePayloadRejectedException>(
            () => NzbValidation.ValidateNzbPayload(bytes, null));

        // Assert
        Assert.That(ex.Message, Does.Contain("empty response"));
    }

    [Test]
    public void ValidateNzbPayload_ThrowsRejectedException_WhenPayloadIsHtml()
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes(HtmlError);

        // Act
        var ex = Assert.Throws<ReleasePayloadRejectedException>(
            () => NzbValidation.ValidateNzbPayload(bytes, "text/html; charset=utf-8"));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex.Message, Does.Contain("HTML page"));
            Assert.That(ex.Transient, Is.True);
        }
    }

    [TestCase(JsonError, true)]
    [TestCase("""{"error":"Request limit reached","code":429}""", true)]
    [TestCase("""{"error":"No such release"}""", false)]
    public void ValidateNzbPayload_ThrowsRejectedException_WhenPayloadIsJson(string payload, bool transient)
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes(payload);

        // Act
        var ex = Assert.Throws<ReleasePayloadRejectedException>(
            () => NzbValidation.ValidateNzbPayload(bytes, "application/json"));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex.Message, Does.Contain("JSON response"));
            Assert.That(ex.Transient, Is.EqualTo(transient));
        }
    }

    [Test]
    public void ValidateNzbPayload_ThrowsRejectedException_WhenPayloadIsCorruptedBytes()
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes("<<<not valid xml at all>>>>>");

        // Act
        var ex = Assert.Throws<ReleasePayloadRejectedException>(
            () => NzbValidation.ValidateNzbPayload(bytes, "application/x-nzb"));

        // Assert
        Assert.That(ex.Message, Does.Contain("not a valid .nzb file"));
    }

    [Test]
    public void ValidateNzbPayload_ThrowsTransientRejectedException_WhenNewznabAuthErrorReturned()
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes(NewznabAuthError);

        // Act
        var ex = Assert.Throws<ReleasePayloadRejectedException>(
            () => NzbValidation.ValidateNzbPayload(bytes, "text/xml"));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex.Message, Does.Contain("Incorrect user credentials"));
            Assert.That(ex.Transient, Is.True);
        }
    }

    [Test]
    public void ValidateNzbPayload_ReportsDisabledApi_WhenIndexerReturns910()
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes("""<error code="910" description="API disabled"/>""");

        // Act
        var error = Assert.Throws<ReleasePayloadRejectedException>(
            () => NzbValidation.ValidateNzbPayload(bytes, "text/xml"));

        // Assert
        Assert.That(error.Message, Does.Contain("API is disabled"));
    }

    [Test]
    public void ValidateNzbPayload_ThrowsTransientRejectedException_WhenNewznabLimitErrorReturned()
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes(NewznabLimitError);

        // Act
        var ex = Assert.Throws<ReleasePayloadRejectedException>(
            () => NzbValidation.ValidateNzbPayload(bytes, "text/xml"));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex.Message, Does.Contain("Request limit reached"));
            Assert.That(ex.Transient, Is.True);
        }
    }

    [Test]
    public void ValidateNzbPayload_ThrowsRejectedException_WhenXmlIsNotNzb()
    {
        // Arrange
        var bytes = Encoding.UTF8.GetBytes(NonNzbXml);

        // Act
        var ex = Assert.Throws<ReleasePayloadRejectedException>(
            () => NzbValidation.ValidateNzbPayload(bytes, "text/xml"));

        // Assert
        Assert.That(ex.Message, Does.Contain("not an .nzb file"));
    }
}
