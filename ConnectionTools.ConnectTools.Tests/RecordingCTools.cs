using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace ConnectionTools.ConnectTools.Tests;

//CTools subclass that records both folder reads, to test the default GetDirectoryEntries
internal sealed class RecordingCTools : CTools
{
    // ReSharper disable once ConvertToPrimaryConstructor
    public RecordingCTools(ConnectToolParameters parameters, ILogger logger) : base(parameters, logger)
    {
    }

    public List<string> Calls { get; } = [];

    public override List<MyFileInfo> GetFilesWithInfo(string? afterRootPath, string? searchPattern, bool logError,
        bool fullNames = false)
    {
        Calls.Add($"files:{afterRootPath}:{searchPattern}:{logError}:{fullNames}");
        return [new MyFileInfo("a.txt", 10)];
    }

    public override List<string> GetSubdirectories(string? afterRootPath, string? searchPattern, bool logError,
        bool fullNames = false)
    {
        Calls.Add($"folders:{afterRootPath}:{searchPattern}:{logError}:{fullNames}");
        return ["sub"];
    }
}
