using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Repositories;
using Magpie.Core;
using Magpie.Core.Caching;
using Magpie.Core.Config;
using Magpie.Core.Extensions;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Paging;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Core.Extensions;

[TestFixture]
public sealed class ExtensionDirectoryTests
{
    private const string SourceUrl = "https://packages.test/v3-flatcontainer";

    private string _root = null!;
    private string _sharedDirectory = null!;
    private Extension _alpha = null!;
    private Extension _beta = null!;
    private List<Extension> _registered = null!;
    private MemoryStream _alphaPackage = null!;
    private Mock<IExtensionRepository> _extensions = null!;
    private MemoryCacheStore _cacheStore = null!;
    private MemoryCacheFactory _cacheFactory = null!;
    private MockHttpMessageHandler _http = null!;
    private HttpClient _client = null!;
    private ExtensionService _subject = null!;

    [SetUp]
    public async Task SetUp()
    {
        _root = Directory.CreateTempSubdirectory("magpie-extensions-").FullName;
        _sharedDirectory = Directory.CreateDirectory(Path.Combine(_root, "upload")).FullName;
        _alpha = new Extension
        {
            Id = Guid.NewGuid(),
            Name = "Alpha",
            PackageId = "Alpha",
            AssemblyName = "Alpha",
            Version = "1.0.0",
            FilePath = Path.Combine(_sharedDirectory, "Alpha.dll")
        };
        _beta = new Extension
        {
            Id = Guid.NewGuid(),
            Name = "Beta",
            PackageId = "Beta",
            AssemblyName = "Beta",
            Version = "1.0.0",
            FilePath = Path.Combine(_sharedDirectory, "Beta.dll")
        };
        await File.WriteAllTextAsync(_alpha.FilePath, "alpha").ConfigureAwait(false);
        await File.WriteAllTextAsync(_beta.FilePath, "beta").ConfigureAwait(false);

        _alphaPackage = new MemoryStream();
        using (var archive = new ZipArchive(_alphaPackage, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(
                await archive.CreateEntry("Alpha.nuspec").OpenAsync().ConfigureAwait(false));
            await writer.WriteAsync("<package><metadata><id>Alpha</id><version>2.0.0</version></metadata></package>")
                .ConfigureAwait(false);
        }

        _alphaPackage.Position = 0;

        _registered = [];
        _extensions = new Mock<IExtensionRepository> { CallBase = true };
        _extensions
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_registered);
        _extensions
            .Setup(repository => repository.GetByIdAsync(_alpha.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_alpha);
        _extensions
            .Setup(repository => repository.QueryAsync(
                It.Is<ExtensionQuery>(query => query.PackageId == "Alpha"),
                It.IsAny<PagingParameter>(),
                It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new PagedList<Extension>
            {
                Items = [.. _registered.Where(extension => extension.PackageId == "Alpha")]
            });
        _extensions
            .Setup(repository => repository.CreateAsync(
                It.IsAny<Extension>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Extension extension, Guid? _, CancellationToken _) => extension);
        _extensions
            .Setup(repository => repository.UpdateAsync(
                It.IsAny<Extension>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _extensions
            .Setup(repository => repository.DeleteAsync(
                _alpha.Id,
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _http = new MockHttpMessageHandler();
        _client = _http.ToHttpClient();
        var sources = new Mock<IExtensionPackageSourceRepository>();
        sources
            .Setup(repository => repository.QueryAllAsync(
                It.IsAny<ExtensionPackageSourceQuery>(),
                It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ExtensionPackageSource { Name = "Test", SourceUrl = SourceUrl, Enabled = true }]);
        _cacheStore = new MemoryCacheStore(TimeProvider.System);
        _cacheFactory = new MemoryCacheFactory(_cacheStore);
        _subject = new ExtensionService(
            Mock.Of<IHttpClientFactory>(factory => factory.CreateClient(It.IsAny<string>()) == _client),
            _extensions.Object,
            sources.Object,
            Mock.Of<IExtensionActivationGenerationRepository>(),
            new("node", false, false, _root, _root, _root, _root, DateTime.UtcNow),
            new MagpieHostOptions(),
            Mock.Of<IExtensionLifecycleManager>(),
            Mock.Of<IEventBus>(),
            _cacheFactory,
            new FileSystem(
                Mock.Of<IBlockedFileTypeRepository>(),
                Mock.Of<IMimeMappingRepository>(),
                _cacheFactory,
                NullLogger<FileSystem>.Instance),
            TimeProvider.System,
            NullLogger<ExtensionService>.Instance);
    }

    [TearDown]
    public async Task TearDown()
    {
        _client.Dispose();
        _http.Dispose();
        _cacheFactory.Dispose();
        _cacheStore.Dispose();
        await _alphaPackage.DisposeAsync().ConfigureAwait(false);
        Directory.Delete(_root, recursive: true);
    }

    [Test]
    public async Task UploadAsync_KeepsTheOtherExtension_WhenTheFileNameMatchesItsDirectory()
    {
        // Arrange
        _registered.Add(_beta);

        // Act
        var result = await _subject.UploadAsync(_alphaPackage, "upload.nupkg", null).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Extension.FilePath, Is.EqualTo(Path.Combine(_root, "Alpha", "Alpha.dll")));
            Assert.That(File.Exists(_beta.FilePath), Is.True);
        }
    }

    [Test]
    public async Task UploadAsync_ReplacesTheDirectory_WhenThePackageIsInstalled()
    {
        // Arrange
        _registered.Add(_alpha);

        // Act
        var result = await _subject.UploadAsync(_alphaPackage, "other.nupkg", null).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Extension.Id, Is.EqualTo(_alpha.Id));
            Assert.That(result.Extension.Version, Is.EqualTo("2.0.0"));
            Assert.That(Directory.GetDirectories(_root), Is.EqualTo([_sharedDirectory]));
            Assert.That(File.Exists(Path.Combine(_sharedDirectory, "Alpha.nuspec")), Is.True);
        }
    }

    [Test]
    public async Task UploadAsync_KeepsTheDirectory_WhenItBelongsToNoExtension()
    {
        // Arrange
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "Alpha")).FullName, "keep.txt");
        await File.WriteAllTextAsync(file, "keep").ConfigureAwait(false);

        // Act
        var result = await _subject.UploadAsync(_alphaPackage, "Alpha.nupkg", null).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(file), Is.True);
            Assert.That(Path.GetDirectoryName(result.Extension.FilePath), Is.Not.EqualTo(Path.GetDirectoryName(file)));
        }
    }

    [Test]
    public async Task UploadAsync_MovesToAnotherDirectory_WhenTheExtensionsShareOne()
    {
        // Arrange
        _registered.AddRange([_alpha, _beta]);

        // Act
        var result = await _subject.UploadAsync(_alphaPackage, "upload.nupkg", null).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Path.GetDirectoryName(result.Extension.FilePath), Is.Not.EqualTo(_sharedDirectory));
            Assert.That(File.Exists(_beta.FilePath), Is.True);
        }
    }

    [Test]
    public void UploadAsync_RestoresTheDirectory_WhenTheUpdateFails()
    {
        // Arrange
        _registered.Add(_alpha);
        _extensions
            .Setup(repository => repository.UpdateAsync(
                It.IsAny<Extension>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The store is unavailable."));

        // Act
        Assert.ThrowsAsync<InvalidOperationException>(
            () => _subject.UploadAsync(_alphaPackage, "upload.nupkg", null));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(_alpha.FilePath), Is.True);
            Assert.That(Directory.GetDirectories(_root), Is.EqualTo([_sharedDirectory]));
        }
    }

    [Test]
    public async Task UpgradeToVersionAsync_MovesToAnotherDirectory_WhenTheExtensionsShareOne()
    {
        // Arrange
        _registered.AddRange([_alpha, _beta]);
        _http.When($"{SourceUrl}/*").Respond("application/octet-stream", _alphaPackage);

        // Act
        var result = await _subject.UpgradeToVersionAsync(_alpha.Id, "2.0.0", null).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Path.GetDirectoryName(result!.Extension.FilePath), Is.Not.EqualTo(_sharedDirectory));
            Assert.That(File.Exists(_beta.FilePath), Is.True);
        }
    }

    [Test]
    public async Task UninstallAsync_DeletesTheDirectory_WhenNoOtherExtensionUsesIt()
    {
        // Arrange
        _registered.Add(_alpha);

        // Act
        await _subject.UninstallAsync(_alpha.Id, null).ConfigureAwait(false);

        // Assert
        Assert.That(Directory.Exists(_sharedDirectory), Is.False);
    }

    [Test]
    public async Task UninstallAsync_KeepsTheDirectory_WhenAnotherExtensionUsesIt()
    {
        // Arrange
        _registered.AddRange([_alpha, _beta]);

        // Act
        await _subject.UninstallAsync(_alpha.Id, null).ConfigureAwait(false);

        // Assert
        Assert.That(File.Exists(_beta.FilePath), Is.True);
    }
}
