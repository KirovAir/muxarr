namespace Muxarr.Core.Utilities;

/// <summary>
/// One version of a file on disk. A different file put at the same path, such as an
/// upgrade Sonarr or Radarr imports, differs in its size or its modified time.
/// </summary>
public readonly record struct FileStamp(long Length, DateTime LastWriteTimeUtc)
{
    // A missing file gets a stamp that matches nothing, itself included.
    public static FileStamp Of(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : new FileStamp(-1, default);
    }

    public bool IsSameFileAs(FileStamp other)
    {
        return Length >= 0 && this == other;
    }
}
