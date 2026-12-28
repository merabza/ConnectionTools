using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ConnectionTools.ConnectTools;
using FluentFTP;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;
using SystemTools.SystemToolsShared;

namespace ConnectionTools.FTPTools;

//ftp:// — დაუშიფრავი კავშირი. ftps:// — TLS: 990 პორტზე კავშირი თავიდანვე დაშიფრულია (implicit), სხვა პორტზე
//(ნაგულისხმევად 21) დაშიფვრა AUTH TLS ბრძანებით იწყება (explicit). სერვერის სერტიფიკატი მოწმდება: არასანდო
//სერტიფიკატით კავშირი არ მყარდება
public sealed class FtpTools : CTools
{
    private const string FtpsScheme = "ftps";
    private const int DefaultFtpPort = 21;
    private const int ImplicitFtpsPort = 990;

    public FtpTools(ConnectToolParameters parameters, ILogger logger, bool useConsole = false) : base(parameters,
        logger, useConsole)
    {
    }

    //FTP კლიენტის შემქმნელი ტესტებისთვის: იმიტირებული კლიენტი რეალური კავშირის ნაცვლად
    internal Func<IFtpClient>? FtpClientFactory { get; init; }

    //იგივე ასინქრონული მეთოდებისთვის
    internal Func<IAsyncFtpClient>? AsyncFtpClientFactory { get; init; }

    //ftps:// მისამართს ნაგულისხმევი პორტი არ აქვს (Uri.Port = -1)
    private int ServerPort => Port > 0 ? Port : DefaultFtpPort;

    internal IFtpClient CreateFtpClient()
    {
        if (FtpClientFactory is not null)
        {
            return FtpClientFactory();
        }

        // ReSharper disable once DisposableConstructor
        var client = new FtpClient(HostName, Parameters.UserName, Parameters.Password, ServerPort);
        Configure(client.Config);
        return client;
    }

    internal IAsyncFtpClient CreateAsyncFtpClient()
    {
        if (AsyncFtpClientFactory is not null)
        {
            return AsyncFtpClientFactory();
        }

        // ReSharper disable once DisposableConstructor
        var client = new AsyncFtpClient(HostName, Parameters.UserName, Parameters.Password, ServerPort);
        Configure(client.Config);
        return client;
    }

    private void Configure(FtpConfig config)
    {
        if (Parameters.SiteRootAddress.StartsWith(FtpsScheme + Uri.SchemeDelimiter,
                StringComparison.OrdinalIgnoreCase))
        {
            config.EncryptionMode = ServerPort == ImplicitFtpsPort
                ? FtpEncryptionMode.Implicit
                : FtpEncryptionMode.Explicit;
        }

        //FluentFTP ".."-ს სახელის შიგნითაც (მაგ. "М.Г..pdf") traversal-ად თვლის და ასეთ ფაილს ვერ ჩამოტვირთავს.
        //გზები StartPath-ისა და სერვერის listing-ის სახელებისგან იკრიბება, ამიტომ ეს შემოწმება აქ საჭირო არ არის
        config.SanitizeTraversal = false;
        //ასევე ";"-ს (და სხვა shell-ის გამყოფებს) სახელში "unix ბრძანებად" თვლის, მაგ. "ისტორიები;თემები.pdf".
        //FTP-ში ბრძანებას მხოლოდ ახალი ხაზი ყოფს, ის კი SanitizeMultiline-ით ისევ მოწმდება
        config.SanitizeControlChars = false;
        //"%"-ს სახელში (მაგ. "100%.txt", "a%20b.txt") URL-კოდირებად თვლის, FTP-ში კი ის ჩვეულებრივი სიმბოლოა
        config.SanitizeUrlEncoding = false;
    }

    public override bool CheckConnection()
    {
        try
        {
            // ReSharper disable once using
            using IFtpClient ftpClient = CreateFtpClient();
            ftpClient.Config.ConnectTimeout *= 256;
            //ftpClient.Connect();
            MultiTryConnect(ftpClient);
            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Ftp client Check Connection Failed");
        }

        return false;
    }

    private void MultiTryConnect(IFtpClient ftpClient)
    {
        CreateConnectPipeline().Execute(ftpClient.Connect);
    }

    private async Task MultiTryConnectAsync(IAsyncFtpClient ftpClient, CancellationToken cancellationToken)
    {
        await CreateConnectPipeline().ExecuteAsync(async token => await ftpClient.Connect(token), cancellationToken);
    }

    private ResiliencePipeline CreateConnectPipeline()
    {
        return new ResiliencePipelineBuilder().AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = 3,
            BackoffType = DelayBackoffType.Linear,
            Delay = TimeSpan.FromSeconds(1),
            ShouldHandle = new PredicateBuilder().Handle<IOException>(),
            OnRetry = retryArgs =>
            {
                int attemptNumber = retryArgs.AttemptNumber;
                Logger.LogError(retryArgs.Outcome.Exception,
                    "Ftp client Check Connection Failed. currentAttempt: {AttemptNumber}", attemptNumber);
                return default;
            }
        }).Build();
    }

    //DownloadFile-ის ასინქრონული ვარიანტი: შეწყვეტას ემორჩილება და შეცდომას არ ყლაპავს — მიზეზი გამომძახებელს
    //გამონაკლისით მიდის. localFilePath — სრული გზა; იქ უკვე არსებული ფაილი თავიდან იწერება
    public async Task DownloadFileAsync(string? afterRootPath, string fileName, string localFilePath,
        CancellationToken cancellationToken = default)
    {
        string source = GetRemotePath(afterRootPath, fileName);

        // ReSharper disable once using
        await using IAsyncFtpClient ftp = CreateAsyncFtpClient();
        await MultiTryConnectAsync(ftp, cancellationToken);
        FtpStatus status = await ftp.DownloadFile(localFilePath, source, FtpLocalExists.Overwrite, FtpVerify.None,
            null, cancellationToken);
        if (status != FtpStatus.Success)
        {
            throw new IOException($"File did not Downloaded: {source}");
        }
    }

    public override bool DownloadFile(string? afterRootPath, string fileName, string folderToDownload,
        string? localFileName = null)
    {
        try
        {
            string source = GetRemotePath(afterRootPath, fileName);
            string fileFullName = Path.Combine(folderToDownload, localFileName ?? fileName);

            if (UseConsole)
            {
                Console.WriteLine($"Download file from {source} to {fileFullName}");
            }

            // ReSharper disable once using
            using IFtpClient ftp = CreateFtpClient();

            MultiTryConnect(ftp);

            ftp.DownloadFile(fileFullName, source);

            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Download File error");
            return false;
        }
    }

    public override string? GetTextFileContent(string? afterRootPath, string fileName)
    {
        try
        {
            string remoteFilePath = GetRemotePath(afterRootPath, fileName);

            // ReSharper disable once using
            using IFtpClient ftp = CreateFtpClient();

            MultiTryConnect(ftp);

            try
            {
                // stream.Position is incremented accordingly to the writes you perform
                //int bufSize = (int)stream.Length;
                //byte[] buffer = new byte[bufSize];
                if (ftp.DownloadBytes(out byte[]? buffer, remoteFilePath))

                    //stream.Read(buffer, 0, bufSize);
                {
                    return Encoding.UTF8.GetString(buffer);
                }

                Logger.LogError("File did not Downloaded");
                return null;
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Download File content error");
                return null;
            }
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Download File content error");
            return null;
        }
    }

    public override bool UploadContentToTextFile(string content, string? afterRootPath, string serverSideFileName)
    {
        try
        {
            string remoteFilePath = GetRemotePath(afterRootPath, serverSideFileName);

            // ReSharper disable once using
            using IFtpClient ftp = CreateFtpClient();
            MultiTryConnect(ftp);

            // open a write-only stream to the file
            //using var stream = ftp.OpenWrite(remoteFilePath);
            try
            {
                // stream.Position is incremented accordingly to the writes you perform
                // convert string to stream
                byte[] byteArray = Encoding.UTF8.GetBytes(content);
                //stream.Write(byteArray, 0, byteArray.Length);

                if (ftp.UploadBytes(byteArray, remoteFilePath) == FtpStatus.Success)
                {
                    return true;
                }

                Logger.LogError("File did not Uploaded");
                return false;
            }
            catch (Exception e)
            {
                Logger.LogError(e, "error on UploadFileToDirectory");
                return false;
            }
        }
        catch (Exception e)
        {
            Logger.LogError(e, "error on UploadFileToDirectory");
            return false;
        }
    }

    public override Task<bool> UploadContentToTextFileAsync(string content, string? afterRootPath,
        string serverSideFileName, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(UploadContentToTextFile(content, afterRootPath, serverSideFileName));
    }

    private string GetRemotePath(string? afterRootPath, string fileName)
    {
        return Path.Combine(GetRemotePath(afterRootPath), fileName)
            .Replace(Path.DirectorySeparatorChar, DirectorySeparatorChar);
    }

    private string GetRemotePath(string? afterRootPath)
    {
        return afterRootPath == null
            ? StartPath
            : Path.Combine(StartPath, afterRootPath).Replace(Path.DirectorySeparatorChar, DirectorySeparatorChar);
    }

    public override bool UploadFile(string pathToFile, string? afterRootPath = null, string? serverSideFileName = null,
        bool allBytesAtOnce = false)
    {
        string remoteFilePath = GetRemotePath(afterRootPath, serverSideFileName ?? Path.GetFileName(pathToFile));

        try
        {
            //if (UseConsole)
            //    Console.WriteLine($"FTPTools UploadFile destination = {remoteFilePath}");
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation("FTPTools UploadFile destination = {RemoteFilePath}", remoteFilePath);
            }

            // ReSharper disable once using
            using IFtpClient ftp = CreateFtpClient();
            MultiTryConnect(ftp);

            // upload a file to an existing FTP directory
            ftp.UploadFile(pathToFile, remoteFilePath);

            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "UploadFile error");
            return false;
        }
    }

    public override bool UploadFileToDirectory(string pathToFile, string afterRootPath)
    {
        return UploadFile(pathToFile, afterRootPath);
    }

    public override bool FileExists(string? afterRootPath, string fileName)
    {
        string remoteFilePath = GetRemotePath(afterRootPath, fileName);

        // ReSharper disable once using
        using IFtpClient conn = CreateFtpClient();
        MultiTryConnect(conn);

        // The last parameter forces FluentFTP to use LIST -a 
        // for getting a list of objects in the parent directory.
        return conn.FileExists(remoteFilePath);
    }

    public override bool DirectoryExists(string? afterRootPath, string dirName)
    {
        string remoteFolderPath = GetRemotePath(afterRootPath, dirName);

        // ReSharper disable once using
        using IFtpClient conn = CreateFtpClient();
        MultiTryConnect(conn);

        // The last parameter forces FluentFTP to use LIST -a 
        // for getting a list of objects in the parent directory.
        return conn.DirectoryExists(remoteFolderPath);
    }

    public override List<MyFileInfo> GetFilesWithInfo(string? afterRootPath, string? searchPattern, bool logError,
        bool fullNames = false)
    {
        return GetDirectoryDetails(afterRootPath, false, true, fullNames, logError, searchPattern);
    }

    public override List<string> GetFiles(string? afterRootPath, string? searchPattern, bool logError,
        bool fullNames = false)
    {
        return
        [
            .. GetDirectoryDetails(afterRootPath, false, true, fullNames, logError, searchPattern)
                .Select(s => s.FileName)
        ];
    }

    public override List<string> GetSubdirectories(string? afterRootPath, string? searchPattern, bool logError,
        bool fullNames = false)
    {
        return
        [
            .. GetDirectoryDetails(afterRootPath, true, false, fullNames, logError, searchPattern)
                .Select(s => s.FileName)
        ];
    }

    //ერთი კავშირი და ერთი listing: ქვეფოლდერები და ფაილები ზომებით. ზომა listing-იდან აიღება — SIZE ბრძანება
    //მხოლოდ მაშინ იგზავნება, როცა listing-მა ზომა ვერ მოგვცა. შეცდომა არ იყლაპება: ჩუმად დაბრუნებული ცარიელი სია
    //გამომძახებლისთვის ფოლდერის გამოტოვებას ნიშნავდა
    public override DirectoryEntries GetDirectoryEntries(string? afterRootPath)
    {
        string remotePath = GetRemotePath(afterRootPath);

        // ReSharper disable once using
        using IFtpClient conn = CreateFtpClient();
        MultiTryConnect(conn);

        List<string> folderNames = [];
        List<MyFileInfo> files = [];
        foreach (FtpListItem item in conn.GetListing(remotePath))
        {
            if (item.Type == FtpObjectType.Directory)
            {
                folderNames.Add(item.Name);
            }
            else if (item.Type == FtpObjectType.File)
            {
                files.Add(new MyFileInfo(item.Name, item.Size > 0 ? item.Size : conn.GetFileSize(item.FullName)));
            }
        }

        return new DirectoryEntries(folderNames, files);
    }

    //GetDirectoryEntries-ის ასინქრონული ვარიანტი; შეცდომას ესეც არ ყლაპავს
    public async Task<DirectoryEntries> GetDirectoryEntriesAsync(string? afterRootPath,
        CancellationToken cancellationToken = default)
    {
        string remotePath = GetRemotePath(afterRootPath);

        // ReSharper disable once using
        await using IAsyncFtpClient conn = CreateAsyncFtpClient();
        await MultiTryConnectAsync(conn, cancellationToken);

        List<string> folderNames = [];
        List<MyFileInfo> files = [];
        foreach (FtpListItem item in await conn.GetListing(remotePath, cancellationToken))
        {
            if (item.Type == FtpObjectType.Directory)
            {
                folderNames.Add(item.Name);
            }
            else if (item.Type == FtpObjectType.File)
            {
                files.Add(new MyFileInfo(item.Name,
                    item.Size > 0 ? item.Size : await conn.GetFileSize(item.FullName, -1, cancellationToken)));
            }
        }

        return new DirectoryEntries(folderNames, files);
    }

    private List<MyFileInfo> GetDirectoryDetails(string? afterRootPath, bool dirs, bool files, bool fullNames,
        bool logError, string? mask)
    {
        var result = new List<MyFileInfo>();

        try
        {
            string remotePath = GetRemotePath(afterRootPath);

            // ReSharper disable once using
            using IFtpClient conn = CreateFtpClient();
            MultiTryConnect(conn);

            // get listing of the files & folders in a specific folder
            result.AddRange(conn.GetListing(remotePath)
                .Where(item =>
                    (dirs && item.Type == FtpObjectType.Directory || files && item.Type == FtpObjectType.File) &&
                    (mask is null || item.Name.FitsMask(mask))).Select(item =>
                    new MyFileInfo(fullNames ? item.FullName : item.Name, conn.GetFileSize(item.FullName))));
        }
        catch (Exception e)
        {
            if (logError)
            {
                Logger.LogError(e, "GetDirectoryDetails error");
            }
        }

        return result;
    }

    public override bool Delete(string? afterRootPath, string fileName)
    {
        try
        {
            string remoteFilePath = GetRemotePath(afterRootPath, fileName);

            if (UseConsole)
            {
                Console.WriteLine($"Delete file {remoteFilePath}");
            }

            // ReSharper disable once using
            using IFtpClient ftp = CreateFtpClient();

            MultiTryConnect(ftp);

            ftp.DeleteFile(remoteFilePath);

            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Delete File error");
            return false;
        }
    }

    public override bool DeleteDirectory(string? afterRootPath, string dirName)
    {
        try
        {
            string remoteDirName = GetRemotePath(afterRootPath, dirName);

            // ReSharper disable once using
            using IFtpClient ftp = CreateFtpClient();

            MultiTryConnect(ftp);

            ftp.DeleteDirectory(remoteDirName);

            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Delete Directory error");
            return false;
        }
    }

    //public override bool DeleteDirectory(string? afterRootPath)
    //{

    //    try
    //    {
    //        string remoteDirPath = GetRemotePath(afterRootPath);

    //        using FtpClient ftp = CreateFtpClient();

    //        ftp.Connect();

    //        ftp.DeleteDirectory(remoteDirPath);

    //        return true;
    //    }
    //    catch (Exception e)
    //    {
    //        Logger.LogError(e, "Delete Directory error");
    //        return false;
    //    }
    //}

    public override bool Rename(string? afterRootPath, string fromFileName, string toFileName)
    {
        try
        {
            string remoteFromFileName = GetRemotePath(afterRootPath, fromFileName);

            string remoteToFileName = GetRemotePath(afterRootPath, toFileName);

            // ReSharper disable once using
            using IFtpClient ftp = CreateFtpClient();

            MultiTryConnect(ftp);

            ftp.Rename(remoteFromFileName, remoteToFileName);

            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Rename File error");
            return false;
        }
    }

    public override bool CreateDirectory(string? afterRootPath, string dirName)
    {
        try
        {
            string remoteFolderName = GetRemotePath(afterRootPath, dirName);

            // ReSharper disable once using
            using IFtpClient ftp = CreateFtpClient();

            MultiTryConnect(ftp);

            ftp.CreateDirectory(remoteFolderName);

            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Create Directory error");
            return false;
        }
    }
}
