using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

using Magpie.Extensions.Transmission;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Transmission;

[TestFixture]
public class TransmissionSettingsTests
{
    [TestCase("true", true)]
    [TestCase("True", true)]
    [TestCase("TRUE", true)]
    [TestCase("1", true)]
    [TestCase("false", false)]
    [TestCase("False", false)]
    [TestCase("FALSE", false)]
    [TestCase("0", false)]
    public void Parse_AddPaused_WhenPausedUsesBooleanLexeme(string paused, bool expected)
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://localhost:9091",
            ["paused"] = paused
        };

        // Act
        var parsed = TransmissionSettings.Parse(settings);

        // Assert
        Assert.That(parsed.AddPaused, Is.EqualTo(expected));
    }

    [TestCase("http://localhost:9091", "http://localhost:9091/transmission/rpc")]
    [TestCase("http://localhost:9091/", "http://localhost:9091/transmission/rpc")]
    [TestCase("http://localhost:9091/transmission", "http://localhost:9091/transmission/rpc")]
    [TestCase("http://localhost:9091/transmission/", "http://localhost:9091/transmission/rpc")]
    [TestCase("http://localhost:9091/transmission/rpc", "http://localhost:9091/transmission/rpc")]
    [TestCase("http://proxy.local:8080/prefix", "http://proxy.local:8080/prefix/transmission/rpc")]
    public void Parse_NormalizedRpcUri_WhenHostProvided(string host, string expectedUri)
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = host
        };

        // Act
        var parsed = TransmissionSettings.Parse(settings);

        // Assert
        Assert.That(parsed.Host.AbsoluteUri, Is.EqualTo(expectedUri));
    }

    [Test]
    public void Parse_CredentialsAndDownloadDirectory_WhenSpecified()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://localhost:9091",
            ["username"] = "admin",
            ["password"] = "secret",
            ["downloadDirectory"] = "/downloads/completed"
        };

        // Act
        var parsed = TransmissionSettings.Parse(settings);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.Username, Is.EqualTo("admin"));
            Assert.That(parsed.Password, Is.EqualTo("secret"));
            Assert.That(parsed.DownloadDirectory, Is.EqualTo("/downloads/completed"));
        }
    }

    [Test]
    public void Parse_ThrowsValidationException_WhenHostIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string>();

        // Act & Assert
        Assert.Throws<ValidationException>(() => TransmissionSettings.Parse(settings));
    }

    [Test]
    public void Parse_ThrowsValidationException_WhenHostIsInvalidUri()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "not a uri"
        };

        // Act & Assert
        Assert.Throws<ValidationException>(() => TransmissionSettings.Parse(settings));
    }
}
