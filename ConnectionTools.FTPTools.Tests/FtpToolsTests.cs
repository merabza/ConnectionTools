using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ConnectionTools.ConnectTools;
using FluentFTP;
using FluentFTP.Exceptions;
using FluentFTP.Helpers;
using Microsoft.Extensions.Logging;
using Moq;

namespace ConnectionTools.FTPTools.Tests;

public sealed class FtpToolsTests
{
    private const string LocalFolder = @"C:\local";

    private readonly FtpConfig _config = new();
    private readonly Mock<IFtpClient> _ftpClient = new();
    private readonly RecordingLogger _logger = new();

    public FtpToolsTests()
    {
        _ftpClient.SetupGet(client => client.Config).Returns(_config);
    }

    private FtpTools CreateTools(bool useConsole = false)
    {
        ConnectToolParameters parameters = ConnectToolParameters.Create("ftp://host:2121/root", "user", "pass")!;
        return new FtpTools(parameters, _logger, useConsole) { FtpClientFactory = () => _ftpClient.Object };
    }

    private static FtpListItem Item(string name, FtpObjectType type, long size)
    {
        return new FtpListItem { Name = name, FullName = "/root/" + name, Type = type, Size = size };
    }

    private void SetupListing(params FtpListItem[] items)
    {
        _ftpClient.Setup(client => client.GetListing("/root")).Returns(items);
    }

    private static string CaptureConsole(Action action)
    {
        TextWriter original = Console.Out;
        // ReSharper disable once using
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        Console.SetOut(writer);
        try
        {
            action();
        }
        finally
        {
            Console.SetOut(original);
        }

        return writer.ToString();
    }

    [Fact]
    public void CheckConnection_WhenConnectSucceeds_ReturnsTrueAndExtendsConnectTimeout()
    {
        // Arrange
        _config.ConnectTimeout = 100;
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.CheckConnection();

        // Assert
        Assert.True(result);
        Assert.Equal(25600, _config.ConnectTimeout);
        _ftpClient.Verify(client => client.Connect(), Times.Once);
        _ftpClient.Verify(client => client.Dispose(), Times.Once);
    }

    [Fact]
    public void CheckConnection_WhenConnectFails_ReturnsFalseAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.Connect()).Throws(new InvalidOperationException("refused"));
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.CheckConnection();

        // Assert
        Assert.False(result);
        Assert.True(_logger.Contains(LogLevel.Error, "Ftp client Check Connection Failed"));
    }

    [Fact]
    public void CheckConnection_WhenFirstConnectHasIoError_RetriesAndSucceeds()
    {
        // Arrange
        _ftpClient.SetupSequence(client => client.Connect()).Throws(new IOException("reset")).Pass();
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.CheckConnection();

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.Connect(), Times.Exactly(2));
        Assert.True(_logger.Contains(LogLevel.Error, "currentAttempt: 0"));
    }

    [Fact]
    public void CreateFtpClient_WithoutFactory_CreatesClientForConfiguredServer()
    {
        // Arrange
        ConnectToolParameters parameters = ConnectToolParameters.Create("ftp://host:2121/root", "user", "pass")!;
        var tools = new FtpTools(parameters, _logger);

        // Act
        using IFtpClient client = tools.CreateFtpClient();

        // Assert
        Assert.IsType<FtpClient>(client);
        Assert.Equal("host", client.Host);
        Assert.Equal(2121, client.Port);
        Assert.Equal("user", client.Credentials.UserName);
        Assert.Equal("pass", client.Credentials.Password);
    }

    [Fact]
    public void CreateFtpClient_WithoutFactory_AllowsDoubleDotsInsideFileNames()
    {
        // Arrange
        ConnectToolParameters parameters = ConnectToolParameters.Create("ftp://host:2121/root", "user", "pass")!;
        var tools = new FtpTools(parameters, _logger);

        // Act
        using IFtpClient client = tools.CreateFtpClient();

        // Assert
        Assert.False(client.Config.SanitizeTraversal);
    }

    [Theory]
    [InlineData("/root/EBooks/Texts/დავიწყებული ისტორიები;კათოლიკური და ებრაელი თემები ქუთაისში.pdf")]
    [InlineData("/root/EBooks/Основы авиации Ефимова М.Г..pdf")]
    [InlineData("/root/a & b | c.txt")]
    [InlineData("/root/100% $(x) `y`.txt")]
    [InlineData("/root/a%20b.txt")]
    public void CreateFtpClient_WithoutFactory_SanitizerKeepsServerFileNames(string path)
    {
        // Arrange
        ConnectToolParameters parameters = ConnectToolParameters.Create("ftp://host:2121/root", "user", "pass")!;
        var tools = new FtpTools(parameters, _logger);
        using var client = (FtpClient)tools.CreateFtpClient();

        // Act
        string sanitized = SanitizerModule.SanitizePath(client, path);

        // Assert
        Assert.Equal(path, sanitized);
    }

    [Fact]
    public void CreateFtpClient_WithoutFactory_SanitizerStillRejectsNewLines()
    {
        // Arrange
        ConnectToolParameters parameters = ConnectToolParameters.Create("ftp://host:2121/root", "user", "pass")!;
        var tools = new FtpTools(parameters, _logger);
        using var client = (FtpClient)tools.CreateFtpClient();

        // Act, Assert
        Assert.Throws<FtpSanitizeException>(() => SanitizerModule.SanitizePath(client, "/root/a.txt\r\nDELE b.txt"));
    }

    [Theory]
    [InlineData("ftp://host/root", 21, FtpEncryptionMode.None)]
    [InlineData("ftps://host/root", 21, FtpEncryptionMode.Explicit)]
    [InlineData("FTPS://host:2121/root", 2121, FtpEncryptionMode.Explicit)]
    [InlineData("ftps://host:990/root", 990, FtpEncryptionMode.Implicit)]
    public async Task CreateClients_ChooseEncryptionAndPortByAddress(string address, int port, FtpEncryptionMode mode)
    {
        // Arrange
        ConnectToolParameters parameters = ConnectToolParameters.Create(address, "user", "pass")!;
        var tools = new FtpTools(parameters, _logger);

        // Act
        using IFtpClient client = tools.CreateFtpClient();
        await using IAsyncFtpClient asyncClient = tools.CreateAsyncFtpClient();

        // Assert
        Assert.Equal(("host", port, mode), (client.Host, client.Port, client.Config.EncryptionMode));
        Assert.Equal(("host", port, mode), (asyncClient.Host, asyncClient.Port, asyncClient.Config.EncryptionMode));
        Assert.Equal("pass", asyncClient.Credentials.Password);
        Assert.False(asyncClient.Config.ValidateAnyCertificate);
        Assert.False(asyncClient.Config.SanitizeTraversal);
        Assert.False(asyncClient.Config.SanitizeControlChars);
        Assert.False(asyncClient.Config.SanitizeUrlEncoding);
    }

    [Fact]
    public async Task DownloadFileAsync_DecodesStartPathAndOverwritesLocalFile()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        Mock<IAsyncFtpClient> client = new();
        client.Setup(c => c.DownloadFile(@"C:\local\x.part", "/წიგნი/a b/ქვე/ა.pdf", FtpLocalExists.Overwrite,
            FtpVerify.None, null, cancellation.Token)).ReturnsAsync(FtpStatus.Success);
        FtpTools tools = CreateAsyncTools(client, "ftp://host/წიგნი/a b");

        // Act
        await tools.DownloadFileAsync("ქვე", "ა.pdf", @"C:\local\x.part", cancellation.Token);

        // Assert
        client.VerifyAll();
        client.Verify(c => c.Connect(It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task DownloadFileAsync_WhenNotDownloaded_Throws()
    {
        // Arrange
        Mock<IAsyncFtpClient> client = new();
        client.Setup(c => c.DownloadFile(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<FtpLocalExists>(),
                It.IsAny<FtpVerify>(), It.IsAny<IProgress<FtpProgress>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(FtpStatus.Failed);
        FtpTools tools = CreateAsyncTools(client, "ftp://host/root");

        // Act, Assert
        var exception =
            await Assert.ThrowsAsync<IOException>(() => tools.DownloadFileAsync(null, "a.pdf", @"C:\local\a.pdf"));
        Assert.Contains("/root/a.pdf", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DownloadFileAsync_WhenCancelled_StopsWithoutDownloading()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        Mock<IAsyncFtpClient> client = new();
        FtpTools tools = CreateAsyncTools(client, "ftp://host/root");

        // Act, Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tools.DownloadFileAsync(null, "a.pdf", @"C:\local\a.pdf", cancellation.Token));
        client.Verify(
            c => c.DownloadFile(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<FtpLocalExists>(),
                It.IsAny<FtpVerify>(), It.IsAny<IProgress<FtpProgress>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetDirectoryEntriesAsync_RetriesConnectAndReadsFoldersAndSizes()
    {
        // Arrange
        Mock<IAsyncFtpClient> client = new();
        client.SetupSequence(c => c.Connect(It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("reset"))
            .Returns(Task.CompletedTask);
        client.Setup(c => c.GetListing("/root/ქვე", It.IsAny<CancellationToken>())).ReturnsAsync([
            Item("sub", FtpObjectType.Directory, 0), Item("a.pdf", FtpObjectType.File, 10),
            Item("b.pdf", FtpObjectType.File, 0), Item("link", FtpObjectType.Link, 0)
        ]);
        client.Setup(c => c.GetFileSize("/root/b.pdf", -1, It.IsAny<CancellationToken>())).ReturnsAsync(7);
        FtpTools tools = CreateAsyncTools(client, "ftp://host/root");

        // Act
        DirectoryEntries entries = await tools.GetDirectoryEntriesAsync("ქვე");

        // Assert
        Assert.Equal(["sub"], entries.FolderNames);
        Assert.Equal([("a.pdf", 10L), ("b.pdf", 7L)], entries.Files.Select(f => (f.FileName, f.FileLength)));
    }

    [Fact]
    public async Task GetDirectoryEntriesAsync_WhenListingFails_Throws()
    {
        // Arrange
        Mock<IAsyncFtpClient> client = new();
        client.Setup(c => c.GetListing("/root", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FtpCommandException("550", "denied"));
        FtpTools tools = CreateAsyncTools(client, "ftp://host/root");

        // Act, Assert
        await Assert.ThrowsAsync<FtpCommandException>(() => tools.GetDirectoryEntriesAsync(null));
    }

    private FtpTools CreateAsyncTools(Mock<IAsyncFtpClient> client, string address)
    {
        ConnectToolParameters parameters = ConnectToolParameters.Create(address, "user", "pass")!;
        return new FtpTools(parameters, _logger) { AsyncFtpClientFactory = () => client.Object };
    }

    [Fact]
    public void CreateFtpClient_WithFactory_ReturnsFactoryClient()
    {
        // Arrange
        FtpTools tools = CreateTools();

        // Act
        IFtpClient client = tools.CreateFtpClient();

        // Assert
        Assert.Same(_ftpClient.Object, client);
    }

    [Fact]
    public void DownloadFile_WhenFileNameContainsDoubleDot_DownloadsIt()
    {
        // Arrange
        const string fileName = "Основы авиации Ефимова М.Г..pdf";
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.DownloadFile("EBooks/1. ავიაცია", fileName, LocalFolder, fileName + ".dwn");

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.DownloadFile(Path.Combine(LocalFolder, fileName + ".dwn"),
            "/root/EBooks/1. ავიაცია/" + fileName, It.IsAny<FtpLocalExists>(), It.IsAny<FtpVerify>(),
            It.IsAny<Action<FtpProgress>>()), Times.Once);
    }

    [Fact]
    public void DownloadFile_WithLocalFileName_DownloadsRemoteFileToLocalName()
    {
        // Arrange
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.DownloadFile("sub", "file.txt", LocalFolder, "local.txt");

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.DownloadFile(Path.Combine(LocalFolder, "local.txt"), "/root/sub/file.txt",
            It.IsAny<FtpLocalExists>(), It.IsAny<FtpVerify>(), It.IsAny<Action<FtpProgress>>()), Times.Once);
        _ftpClient.Verify(client => client.Connect(), Times.Once);
        _ftpClient.Verify(client => client.Dispose(), Times.Once);
    }

    [Fact]
    public void DownloadFile_WithoutLocalFileName_KeepsRemoteName()
    {
        // Arrange
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.DownloadFile(null, "file.txt", LocalFolder);

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.DownloadFile(Path.Combine(LocalFolder, "file.txt"), "/root/file.txt",
            It.IsAny<FtpLocalExists>(), It.IsAny<FtpVerify>(), It.IsAny<Action<FtpProgress>>()), Times.Once);
    }

    [Fact]
    public void DownloadFile_WithConsole_PrintsTransfer()
    {
        // Arrange
        FtpTools tools = CreateTools(true);

        // Act
        string output = CaptureConsole(() => tools.DownloadFile("sub", "file.txt", LocalFolder));

        // Assert
        Assert.Contains("Download file from /root/sub/file.txt to " + Path.Combine(LocalFolder, "file.txt"), output,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadFile_WhenTransferFails_ReturnsFalseAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.DownloadFile(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<FtpLocalExists>(), It.IsAny<FtpVerify>(), It.IsAny<Action<FtpProgress>>()))
            .Throws(new IOException("broken"));
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.DownloadFile("sub", "file.txt", LocalFolder);

        // Assert
        Assert.False(result);
        Assert.True(_logger.Contains(LogLevel.Error, "Download File error"));
    }

    [Fact]
    public void GetTextFileContent_WhenDownloaded_ReturnsUtf8Text()
    {
        // Arrange
        byte[] content = Encoding.UTF8.GetBytes("გამარჯობა");
        _ftpClient.Setup(client => client.DownloadBytes(out content, "/root/sub/notes.txt", It.IsAny<long>(),
            It.IsAny<Action<FtpProgress>>(), It.IsAny<long>())).Returns(true);
        FtpTools tools = CreateTools();

        // Act
        string? result = tools.GetTextFileContent("sub", "notes.txt");

        // Assert
        Assert.Equal("გამარჯობა", result);
        _ftpClient.Verify(client => client.Dispose(), Times.Once);
    }

    [Fact]
    public void GetTextFileContent_WhenNotDownloaded_ReturnsNullAndLogsError()
    {
        // Arrange
        byte[] content = [];
        _ftpClient.Setup(client => client.DownloadBytes(out content, It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<Action<FtpProgress>>(), It.IsAny<long>())).Returns(false);
        FtpTools tools = CreateTools();

        // Act
        string? result = tools.GetTextFileContent(null, "notes.txt");

        // Assert
        Assert.Null(result);
        Assert.True(_logger.Contains(LogLevel.Error, "File did not Downloaded"));
    }

    [Fact]
    public void GetTextFileContent_WhenDownloadThrows_ReturnsNullAndLogsError()
    {
        // Arrange
        byte[] content = [];
        _ftpClient.Setup(client => client.DownloadBytes(out content, It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<Action<FtpProgress>>(), It.IsAny<long>())).Throws(new IOException("broken"));
        FtpTools tools = CreateTools();

        // Act
        string? result = tools.GetTextFileContent(null, "notes.txt");

        // Assert
        Assert.Null(result);
        Assert.True(_logger.Contains(LogLevel.Error, "Download File content error"));
    }

    [Fact]
    public void GetTextFileContent_WhenConnectFails_ReturnsNullAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.Connect()).Throws(new InvalidOperationException("refused"));
        FtpTools tools = CreateTools();

        // Act
        string? result = tools.GetTextFileContent(null, "notes.txt");

        // Assert
        Assert.Null(result);
        Assert.True(_logger.Contains(LogLevel.Error, "Download File content error"));
    }

    [Fact]
    public void UploadContentToTextFile_WhenUploaded_ReturnsTrue()
    {
        // Arrange
        _ftpClient.Setup(client => client.UploadBytes(It.IsAny<byte[]>(), "/root/sub/notes.txt",
                It.IsAny<FtpRemoteExists>(), It.IsAny<bool>(), It.IsAny<Action<FtpProgress>>()))
            .Returns(FtpStatus.Success);
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.UploadContentToTextFile("ტექსტი", "sub", "notes.txt");

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.UploadBytes(Encoding.UTF8.GetBytes("ტექსტი"), "/root/sub/notes.txt",
            It.IsAny<FtpRemoteExists>(), It.IsAny<bool>(), It.IsAny<Action<FtpProgress>>()), Times.Once);
    }

    [Fact]
    public void UploadContentToTextFile_WhenUploadNotSuccessful_ReturnsFalseAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.UploadBytes(It.IsAny<byte[]>(), It.IsAny<string>(),
                It.IsAny<FtpRemoteExists>(), It.IsAny<bool>(), It.IsAny<Action<FtpProgress>>()))
            .Returns(FtpStatus.Failed);
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.UploadContentToTextFile("text", null, "notes.txt");

        // Assert
        Assert.False(result);
        Assert.True(_logger.Contains(LogLevel.Error, "File did not Uploaded"));
    }

    [Fact]
    public void UploadContentToTextFile_WhenUploadThrows_ReturnsFalseAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.UploadBytes(It.IsAny<byte[]>(), It.IsAny<string>(),
                It.IsAny<FtpRemoteExists>(), It.IsAny<bool>(), It.IsAny<Action<FtpProgress>>()))
            .Throws(new IOException("broken"));
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.UploadContentToTextFile("text", null, "notes.txt");

        // Assert
        Assert.False(result);
        Assert.True(_logger.Contains(LogLevel.Error, "error on UploadFileToDirectory"));
    }

    [Fact]
    public void UploadContentToTextFile_WhenConnectFails_ReturnsFalseAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.Connect()).Throws(new InvalidOperationException("refused"));
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.UploadContentToTextFile("text", null, "notes.txt");

        // Assert
        Assert.False(result);
        Assert.True(_logger.Contains(LogLevel.Error, "error on UploadFileToDirectory"));
    }

    [Fact]
    public async Task UploadContentToTextFileAsync_ReturnsSynchronousResult()
    {
        // Arrange
        _ftpClient.Setup(client => client.UploadBytes(It.IsAny<byte[]>(), It.IsAny<string>(),
                It.IsAny<FtpRemoteExists>(), It.IsAny<bool>(), It.IsAny<Action<FtpProgress>>()))
            .Returns(FtpStatus.Success);
        FtpTools tools = CreateTools();

        // Act
        bool result = await tools.UploadContentToTextFileAsync("text", null, "notes.txt", CancellationToken.None);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void UploadFile_WithoutServerSideName_UsesLocalFileName()
    {
        // Arrange
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.UploadFile(Path.Combine(LocalFolder, "name.txt"), "up");

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.UploadFile(Path.Combine(LocalFolder, "name.txt"), "/root/up/name.txt",
            It.IsAny<FtpRemoteExists>(), It.IsAny<bool>(), It.IsAny<FtpVerify>(), It.IsAny<Action<FtpProgress>>()),
            Times.Once);
        Assert.True(_logger.Contains(LogLevel.Information, "FTPTools UploadFile destination = /root/up/name.txt"));
    }

    [Fact]
    public void UploadFile_WithServerSideName_UsesGivenName()
    {
        // Arrange
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.UploadFile(Path.Combine(LocalFolder, "name.txt"), null, "other.txt");

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.UploadFile(It.IsAny<string>(), "/root/other.txt",
            It.IsAny<FtpRemoteExists>(), It.IsAny<bool>(), It.IsAny<FtpVerify>(), It.IsAny<Action<FtpProgress>>()),
            Times.Once);
    }

    [Fact]
    public void UploadFile_WhenTransferFails_ReturnsFalseAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.UploadFile(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<FtpRemoteExists>(), It.IsAny<bool>(), It.IsAny<FtpVerify>(),
                It.IsAny<Action<FtpProgress>>()))
            .Throws(new IOException("broken"));
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.UploadFile(Path.Combine(LocalFolder, "name.txt"));

        // Assert
        Assert.False(result);
        Assert.True(_logger.Contains(LogLevel.Error, "UploadFile error"));
    }

    [Fact]
    public void UploadFileToDirectory_UploadsIntoGivenDirectory()
    {
        // Arrange
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.UploadFileToDirectory(Path.Combine(LocalFolder, "name.txt"), "dir");

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.UploadFile(It.IsAny<string>(), "/root/dir/name.txt",
            It.IsAny<FtpRemoteExists>(), It.IsAny<bool>(), It.IsAny<FtpVerify>(), It.IsAny<Action<FtpProgress>>()),
            Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FileExists_ReturnsServerAnswer(bool exists)
    {
        // Arrange
        _ftpClient.Setup(client => client.FileExists("/root/sub/file.txt")).Returns(exists);
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.FileExists("sub", "file.txt");

        // Assert
        Assert.Equal(exists, result);
        _ftpClient.Verify(client => client.Dispose(), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DirectoryExists_ReturnsServerAnswer(bool exists)
    {
        // Arrange
        _ftpClient.Setup(client => client.DirectoryExists("/root/a/b")).Returns(exists);
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.DirectoryExists(@"a", "b");

        // Assert
        Assert.Equal(exists, result);
    }

    [Fact]
    public void GetFilesWithInfo_ReturnsFilesWithSizesFromSizeCommand()
    {
        // Arrange
        SetupListing(Item("sub", FtpObjectType.Directory, 0), Item("a.txt", FtpObjectType.File, 5),
            Item("b.log", FtpObjectType.File, 6), Item("link", FtpObjectType.Link, 7));
        _ftpClient.Setup(client => client.GetFileSize("/root/a.txt", It.IsAny<long>())).Returns(50);
        _ftpClient.Setup(client => client.GetFileSize("/root/b.log", It.IsAny<long>())).Returns(60);
        FtpTools tools = CreateTools();

        // Act
        var result = tools.GetFilesWithInfo(null, null, true);

        // Assert
        Assert.Equal(["a.txt:50", "b.log:60"], result.Select(file => $"{file.FileName}:{file.FileLength}"));
    }

    [Fact]
    public void GetFilesWithInfo_WithMaskAndFullNames_FiltersAndReturnsFullNames()
    {
        // Arrange
        SetupListing(Item("a.txt", FtpObjectType.File, 5), Item("b.log", FtpObjectType.File, 6));
        FtpTools tools = CreateTools();

        // Act
        var result = tools.GetFilesWithInfo(null, "*.txt", true, true);

        // Assert
        Assert.Equal("/root/a.txt", Assert.Single(result).FileName);
    }

    [Fact]
    public void GetFiles_ReturnsFileNamesOnly()
    {
        // Arrange
        SetupListing(Item("sub", FtpObjectType.Directory, 0), Item("a.txt", FtpObjectType.File, 5));
        FtpTools tools = CreateTools();

        // Act
        var result = tools.GetFiles(null, null, true);

        // Assert
        Assert.Equal("a.txt", Assert.Single(result));
    }

    [Fact]
    public void GetSubdirectories_ReturnsDirectoryNamesOnly()
    {
        // Arrange
        SetupListing(Item("sub", FtpObjectType.Directory, 0), Item("a.txt", FtpObjectType.File, 5));
        FtpTools tools = CreateTools();

        // Act
        var result = tools.GetSubdirectories(null, null, true);

        // Assert
        Assert.Equal("sub", Assert.Single(result));
    }

    [Fact]
    public void GetFilesWithInfo_WhenListingFails_ReturnsEmptyListAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.GetListing(It.IsAny<string>())).Throws(new IOException("broken"));
        FtpTools tools = CreateTools();

        // Act
        var result = tools.GetFilesWithInfo("sub", null, true);

        // Assert
        Assert.Empty(result);
        Assert.True(_logger.Contains(LogLevel.Error, "GetDirectoryDetails error"));
    }

    [Fact]
    public void GetFilesWithInfo_WhenListingFailsWithoutErrorLogging_ReturnsEmptyListSilently()
    {
        // Arrange
        _ftpClient.Setup(client => client.GetListing(It.IsAny<string>())).Throws(new IOException("broken"));
        FtpTools tools = CreateTools();

        // Act
        var result = tools.GetFilesWithInfo("sub", null, false);

        // Assert
        Assert.Empty(result);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public void GetDirectoryEntries_ReadsFolderOnceAndTakesSizesFromListing()
    {
        // Arrange
        SetupListing(Item("sub", FtpObjectType.Directory, 0), Item("a.txt", FtpObjectType.File, 7),
            Item("empty.txt", FtpObjectType.File, 0), Item("unknown.txt", FtpObjectType.File, -1),
            Item("link", FtpObjectType.Link, 9));
        _ftpClient.Setup(client => client.GetFileSize("/root/empty.txt", It.IsAny<long>())).Returns(0);
        _ftpClient.Setup(client => client.GetFileSize("/root/unknown.txt", It.IsAny<long>())).Returns(99);
        FtpTools tools = CreateTools();

        // Act
        DirectoryEntries entries = tools.GetDirectoryEntries(null);

        // Assert
        Assert.Equal("sub", Assert.Single(entries.FolderNames));
        Assert.Equal(["a.txt:7", "empty.txt:0", "unknown.txt:99"],
            entries.Files.Select(file => $"{file.FileName}:{file.FileLength}"));
        _ftpClient.Verify(client => client.GetListing("/root"), Times.Once);
        _ftpClient.Verify(client => client.GetFileSize("/root/a.txt", It.IsAny<long>()), Times.Never);
        _ftpClient.Verify(client => client.Connect(), Times.Once);
        _ftpClient.Verify(client => client.Dispose(), Times.Once);
    }

    [Fact]
    public void GetDirectoryEntries_ForSubfolder_ListsSubfolderPath()
    {
        // Arrange
        _ftpClient.Setup(client => client.GetListing("/root/a/b")).Returns([Item("c.txt", FtpObjectType.File, 3)]);
        FtpTools tools = CreateTools();

        // Act
        DirectoryEntries entries = tools.GetDirectoryEntries(@"a\b");

        // Assert
        Assert.Equal("c.txt", Assert.Single(entries.Files).FileName);
    }

    [Fact]
    public void GetDirectoryEntries_WhenListingFails_Throws()
    {
        // Arrange
        _ftpClient.Setup(client => client.GetListing(It.IsAny<string>())).Throws(new IOException("421"));
        FtpTools tools = CreateTools();

        // Act & Assert
        var exception = Assert.Throws<IOException>(() => tools.GetDirectoryEntries("sub"));
        Assert.Equal("421", exception.Message);
    }

    [Fact]
    public void Delete_RemovesRemoteFile()
    {
        // Arrange
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.Delete("sub", "file.txt");

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.DeleteFile("/root/sub/file.txt"), Times.Once);
    }

    [Fact]
    public void Delete_WithConsole_PrintsDeletedFile()
    {
        // Arrange
        FtpTools tools = CreateTools(true);

        // Act
        string output = CaptureConsole(() => tools.Delete("sub", "file.txt"));

        // Assert
        Assert.Contains("Delete file /root/sub/file.txt", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Delete_WhenServerFails_ReturnsFalseAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.DeleteFile(It.IsAny<string>())).Throws(new IOException("broken"));
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.Delete(null, "file.txt");

        // Assert
        Assert.False(result);
        Assert.True(_logger.Contains(LogLevel.Error, "Delete File error"));
    }

    [Fact]
    public void DeleteDirectory_RemovesRemoteDirectory()
    {
        // Arrange
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.DeleteDirectory("sub", "dir");

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.DeleteDirectory("/root/sub/dir"), Times.Once);
    }

    [Fact]
    public void DeleteDirectory_WhenServerFails_ReturnsFalseAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.DeleteDirectory(It.IsAny<string>())).Throws(new IOException("broken"));
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.DeleteDirectory(null, "dir");

        // Assert
        Assert.False(result);
        Assert.True(_logger.Contains(LogLevel.Error, "Delete Directory error"));
    }

    [Fact]
    public void Rename_RenamesWithinSameFolder()
    {
        // Arrange
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.Rename("sub", "old.txt", "new.txt");

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.Rename("/root/sub/old.txt", "/root/sub/new.txt"), Times.Once);
    }

    [Fact]
    public void Rename_WhenServerFails_ReturnsFalseAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.Rename(It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new IOException("broken"));
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.Rename(null, "old.txt", "new.txt");

        // Assert
        Assert.False(result);
        Assert.True(_logger.Contains(LogLevel.Error, "Rename File error"));
    }

    [Fact]
    public void CreateDirectory_CreatesRemoteDirectory()
    {
        // Arrange
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.CreateDirectory("sub", "dir");

        // Assert
        Assert.True(result);
        _ftpClient.Verify(client => client.CreateDirectory("/root/sub/dir"), Times.Once);
    }

    [Fact]
    public void CreateDirectory_WhenServerFails_ReturnsFalseAndLogsError()
    {
        // Arrange
        _ftpClient.Setup(client => client.CreateDirectory(It.IsAny<string>())).Throws(new IOException("broken"));
        FtpTools tools = CreateTools();

        // Act
        bool result = tools.CreateDirectory(null, "dir");

        // Assert
        Assert.False(result);
        Assert.True(_logger.Contains(LogLevel.Error, "Create Directory error"));
    }
}
