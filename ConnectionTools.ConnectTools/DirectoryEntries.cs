using System.Collections.Generic;

namespace ConnectionTools.ConnectTools;

//ფოლდერის შიგთავსი ერთი წაკითხვით: ქვეფოლდერების სახელები და ფაილები ზომებით
public sealed class DirectoryEntries
{
    // ReSharper disable once ConvertToPrimaryConstructor
    public DirectoryEntries(List<string> folderNames, List<MyFileInfo> files)
    {
        FolderNames = folderNames;
        Files = files;
    }

    public List<string> FolderNames { get; }

    public List<MyFileInfo> Files { get; }
}
