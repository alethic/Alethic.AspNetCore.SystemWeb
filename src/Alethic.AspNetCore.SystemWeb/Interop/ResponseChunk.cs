using System;
using System.Buffers;

using Microsoft.Win32.SafeHandles;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// One part of ASP.NET's response, copied out of the .NET Framework side's memory; or ASP.NET closing the connection.
/// </summary>
sealed class ResponseChunk : IDisposable
{

    /// <summary>
    /// The status code, on the first part only; <c>0</c> after.
    /// </summary>
    public int StatusCode;

    /// <summary>
    /// The reason phrase, on the first part only, if ASP.NET's status description can be one.
    /// </summary>
    public string? Reason;

    /// <summary>
    /// Alternating header names and values, on the first part only.
    /// </summary>
    public string[]? Headers;

    /// <summary>
    /// Body bytes, rented from the shared pool, or <c>null</c>.
    /// </summary>
    public byte[]? Body;

    /// <summary>
    /// How many bytes of <see cref="Body"/> are the body.
    /// </summary>
    public int BodyLength;

    /// <summary>
    /// A file part of which follows the body bytes, or <c>null</c>.
    /// </summary>
    public SafeFileHandle? File;

    /// <summary>
    /// Where in <see cref="File"/> the part begins.
    /// </summary>
    public long FileOffset;

    /// <summary>
    /// How many bytes of <see cref="File"/> go.
    /// </summary>
    public long FileLength;

    /// <summary>
    /// How many bytes are still to be written.
    /// </summary>
    public long Remaining;

    /// <summary>
    /// Whether ASP.NET has finished the request.
    /// </summary>
    public bool End;

    /// <summary>
    /// Whether ASP.NET could not hand its response over, or the host not take it, so that what came before is incomplete.
    /// </summary>
    public bool Failed;

    /// <summary>
    /// Whether ASP.NET had heard that the client has gone before it sent this, which is then none of the response, but its error
    /// page, say, as a flush has failed.
    /// </summary>
    public bool ForNobody;

    /// <summary>
    /// Whether this is ASP.NET's <c>Response.Close()</c>, which then carries nothing else: it comes after the flushes
    /// before it.
    /// </summary>
    public bool Close;

    /// <summary>
    /// Returns the body bytes to the pool and closes the file. Once only.
    /// </summary>
    public void Dispose()
    {
        if (Body is { } body)
        {
            Body = null;
            ArrayPool<byte>.Shared.Return(body);
        }

        File?.Dispose();
    }

}
