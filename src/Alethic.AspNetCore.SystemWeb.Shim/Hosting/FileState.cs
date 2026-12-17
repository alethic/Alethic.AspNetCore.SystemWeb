using System;
using System.IO;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// A file, or a folder, as it was when this was made: when it was last written to, and how long it was. Throws nothing.
/// </summary>
sealed class FileState
{

    readonly string path;
    readonly (DateTime Written, long Length)? state;

    public FileState(string path)
    {
        this.path = path;
        state = Read(path);
    }

    /// <summary>
    /// Whether the file could be looked at. One that isn't there could.
    /// </summary>
    public bool IsKnown => state != null;

    /// <summary>
    /// Whether the file is still as it was.
    /// </summary>
    public bool IsUnchanged => IsKnown && Read(path).Equals(state);

    static (DateTime Written, long Length)? Read(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return (file.LastWriteTimeUtc, file.Exists ? file.Length : -1);
        }
        catch
        {
            return null;
        }
    }

}
