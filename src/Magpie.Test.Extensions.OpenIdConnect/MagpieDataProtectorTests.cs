using System.Security.Cryptography;
using System.Text;

using Magpie.Extensions.OpenIdConnect;
using Magpie.Sdk.Security;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.OpenIdConnect;

[TestFixture]
public sealed class MagpieDataProtectorTests
{
    private readonly Mock<IDataProtectionProvider> _protector = new();
    private MagpieDataProtector _subject = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _protector.Setup(protector => protector.Protect(It.IsAny<string>()))
            .Returns((string value) => "sealed:" + value);
        _protector.Setup(protector => protector.Unprotect(It.IsAny<string>())).Returns((string value) => value[7..]);
        _subject = new MagpieDataProtector(_protector.Object, "oidc");
    }

    [Test]
    public void Unprotect_ReturnsOriginalBytes_WhenPurposeMatches()
    {
        // Arrange
        var state = _subject.CreateProtector("state");
        var protectedData = state.Protect(Encoding.UTF8.GetBytes("payload"));

        // Act
        var plaintext = state.Unprotect(protectedData);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Encoding.UTF8.GetString(protectedData), Is.EqualTo("sealed:oidc\nstate\ncGF5bG9hZA=="));
            Assert.That(Encoding.UTF8.GetString(plaintext), Is.EqualTo("payload"));
        }
    }

    [TestCase("nonce")]
    [TestCase("state\nnested")]
    public void Unprotect_Throws_WhenPurposeDiffers(string otherPurpose)
    {
        // Arrange
        var protectedData = _subject.CreateProtector(otherPurpose).Protect(Encoding.UTF8.GetBytes("payload"));

        // Act
        var operation = () => _subject.CreateProtector("state").Unprotect(protectedData);

        // Assert
        Assert.That(operation, Throws.InstanceOf<CryptographicException>());
    }
}
