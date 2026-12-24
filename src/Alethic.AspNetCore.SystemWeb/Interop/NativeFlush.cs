using System;
using System.Runtime.InteropServices;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// One part of a response, on its way from ASP.NET to the host: the head, if it has not gone yet, then body bytes, then a
/// stretch of a file, in that order. What it points to is the host's for the length of the call only.
/// </summary>
/// <remarks>
/// Compiled into both Alethic.AspNetCore.SystemWeb and Alethic.AspNetCore.SystemWeb.Shim: see <see cref="NativeBridgeTable"/>.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
unsafe struct NativeFlush
{

    /// <summary>
    /// The status code, with the head; <c>0</c> once the head has gone; negative, with <see cref="End"/>, if ASP.NET's
    /// response could not be handed over, so that what the host has of it is incomplete.
    /// </summary>
    public int StatusCode;

    /// <summary>
    /// Not 0 if ASP.NET has finished the request: the host may then free the request's ID, and nothing may use it after.
    /// </summary>
    public int End;

    /// <summary>
    /// The reason phrase, with the head.
    /// </summary>
    public char* Reason;

    /// <summary>
    /// The length of <see cref="Reason"/> in chars.
    /// </summary>
    public int ReasonLength;

    /// <summary>
    /// The length of <see cref="Headers"/> in chars.
    /// </summary>
    public int HeadersLength;

    /// <summary>
    /// The headers, with the head: names and values, alternating. Each is its length in chars as two chars, high half
    /// first, then its chars, so a value can hold any character.
    /// </summary>
    public char* Headers;

    /// <summary>
    /// Body bytes, or null.
    /// </summary>
    public byte* Body;

    /// <summary>
    /// The length of <see cref="Body"/>.
    /// </summary>
    public int BodyLength;

    /// <summary>
    /// A handle to a file, opened for synchronous reading, part of which follows the body bytes; or null. The host keeps a
    /// duplicate.
    /// </summary>
    public IntPtr File;

    /// <summary>
    /// Where in <see cref="File"/> the part begins.
    /// </summary>
    public long FileOffset;

    /// <summary>
    /// How many bytes of <see cref="File"/> go.
    /// </summary>
    public long FileLength;

    /// <summary>
    /// A manual-reset event the host is to set once there is room again, if it answers with
    /// <see cref="NativeBridgeTable.Wait"/>; or null, if ASP.NET won't wait, as the request ends with this part, or as another
    /// part of the same flush follows it. So the host knows that one follows a part with neither this nor <see cref="End"/>. The
    /// host keeps a duplicate.
    /// </summary>
    public IntPtr Room;

    /// <summary>
    /// With <see cref="End"/>: the error ASP.NET answered the request with, as the application left it after its
    /// <c>Application_Error</c>, as text, its <c>ToString()</c>; or null, if there was none or the application cleared it.
    /// </summary>
    public char* Error;

    /// <summary>
    /// The length of <see cref="Error"/> in chars.
    /// </summary>
    public int ErrorLength;

    /// <summary>
    /// With <see cref="Error"/>: the status the error stands for. Below 500 for one that says the request was at fault,
    /// a page that isn't there say; 500 or above for a failure of the application's.
    /// </summary>
    public int ErrorStatus;

}
