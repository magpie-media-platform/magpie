using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Ldap;

using Novell.Directory.Ldap;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Ldap;

[TestFixture]
public sealed class LdapConnectionFactoryTests
{
    private TcpListener _silentServer = null!;

    [SetUp]
    public void SetUp()
    {
        _silentServer = new TcpListener(IPAddress.Loopback, 0);
        _silentServer.Start();
    }

    [TearDown]
    public void TearDown()
    {
        _silentServer.Dispose();
    }

    [Test]
    public async Task AuthenticateAsync_ReleasesEveryLogin_WhenManyWaitForASilentServer()
    {
        // Arrange
        var settings = LdapSettings.Parse(new Dictionary<string, string>
        {
            ["host"] = "127.0.0.1",
            ["port"] = ((IPEndPoint)_silentServer.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture),
            ["timeoutSeconds"] = "1",
            ["bindDn"] = "cn=reader",
            ["bindPassword"] = "password",
            ["baseDn"] = "dc=example"
        });
        var directory = new LdapDirectory(new LdapConnectionFactory());

        // Act
        var logins = Enumerable.Range(0, 40)
            .Select(_ => directory.AuthenticateAsync(settings, "alice", "password", CancellationToken.None))
            .ToArray();
        await Task.WhenAny(Task.WhenAll(logins), Task.Delay(TimeSpan.FromSeconds(6))).ConfigureAwait(false);

        // Assert
        Assert.That(logins.Count(login => login.IsCanceled), Is.EqualTo(40));
    }

    [Test]
    public async Task AuthenticateAsync_LeavesTheQueue_WhenTheCallerCancelsAWaitingLogin()
    {
        // Arrange
        var settings = LdapSettings.Parse(new Dictionary<string, string>
        {
            ["host"] = "127.0.0.1",
            ["port"] = ((IPEndPoint)_silentServer.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture),
            ["timeoutSeconds"] = "4",
            ["bindDn"] = "cn=reader",
            ["bindPassword"] = "password",
            ["baseDn"] = "dc=example"
        });
        var directory = new LdapDirectory(new LdapConnectionFactory());
        using var caller = new CancellationTokenSource();
        var running = Enumerable.Range(0, 4)
            .Select(_ => directory.AuthenticateAsync(settings, "alice", "password", CancellationToken.None))
            .ToArray();
        var waiting = directory.AuthenticateAsync(settings, "bob", "password", caller.Token);

        // Act
        await caller.CancelAsync().ConfigureAwait(false);
        await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        var left = waiting.IsCanceled;
        await Task.WhenAny(Task.WhenAll([.. running, waiting]), Task.Delay(TimeSpan.FromSeconds(10)))
            .ConfigureAwait(false);

        // Assert
        Assert.That(left, Is.True);
    }

    [Test]
    public async Task Create_SendsNothingInClearText_WhenItConnects()
    {
        // Arrange
        using var connection = new LdapConnectionFactory().Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var received = new byte[1];
        var accepted = _silentServer.AcceptTcpClientAsync(timeout.Token);

        // Act
        var connect = connection.ConnectAsync(
            "127.0.0.1",
            ((IPEndPoint)_silentServer.LocalEndpoint).Port,
            timeout.Token);
        using var client = await accepted.ConfigureAwait(false);
        await client.GetStream().ReadExactlyAsync(received, timeout.Token).ConfigureAwait(false);
        await timeout.CancelAsync().ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(received[0], Is.EqualTo(0x16));
            Assert.That(async () => await connect.ConfigureAwait(false), Throws.Exception);
        }
    }

    [Test]
    public async Task Create_RefusesTheServer_WhenItsCertificateIsNotTrusted()
    {
        // Arrange
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=ldap.example.test",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var created = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var connection = new LdapConnectionFactory().Create();
        var accepted = _silentServer.AcceptTcpClientAsync(timeout.Token);

        // Act
        var connect = connection.ConnectAsync(
            "127.0.0.1",
            ((IPEndPoint)_silentServer.LocalEndpoint).Port,
            timeout.Token);
        using var client = await accepted.ConfigureAwait(false);
        using var stream = new SslStream(client.GetStream());
        var handshake = stream.AuthenticateAsServerAsync(certificate);

        // Assert
        Assert.That(async () => await connect.ConfigureAwait(false), Throws.InstanceOf<AuthenticationException>());
        await Task.WhenAny(handshake).ConfigureAwait(false);
    }
}
