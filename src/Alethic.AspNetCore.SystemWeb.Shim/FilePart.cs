using System;
using System.IO;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Part of a file in a response, which the host reads as it sends it.
/// </summary>
sealed class FilePart : IDisposable
{

    public FilePart(FileStream stream, long offset, long length, int position)
    {
        Stream = stream;
        Offset = offset;
        Length = length;
        Position = position;
    }

    public FileStream Stream { get; }

    /// <summary>
    /// Where in the file the part begins.
    /// </summary>
    public long Offset { get; }

    public long Length { get; }

    /// <summary>
    /// How many of the body bytes handed over with it go before it.
    /// </summary>
    public int Position { get; }

    public void Dispose() => Stream.Dispose();

}
