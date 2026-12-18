using System;
using System.Text;

namespace Alethic.AspNetCore.SystemWeb.Shim.Interop;

/// <summary>
/// Hands a response to the host through the native callbacks, for one request. The arrays passed stay pinned for the
/// duration of each call, and the host copies what it needs before returning. Nothing follows the end of the request,
/// after which the host may free the request's ID.
/// </summary>
sealed unsafe class NativeResponseSink : IResponseSink
{

    readonly long request;
    bool ended;

    public NativeResponseSink(long request)
    {
        this.request = request;
    }

    public void Flush(int statusCode, string? reasonPhrase, string[]? headerNames, string[]? headerValues, byte[]? body, bool endOfRequest)
    {
        if (ended)
            return;

        string? headers = null;
        if (statusCode != 0 && headerNames != null && headerValues != null)
        {
            // lengths, not delimiters: with header checking off, ASP.NET passes any character on, NUL included
            var b = new StringBuilder();
            for (var i = 0; i < headerNames.Length; i++)
            {
                AppendString(b, headerNames[i]);
                AppendString(b, headerValues[i]);
            }

            headers = b.ToString();
        }

        fixed (char* r = reasonPhrase)
        fixed (char* h = headers)
        fixed (byte* d = body)
        {
            if (!endOfRequest)
            {
                HostCallbacks.Flush(request, statusCode, r, reasonPhrase?.Length ?? 0, h, headers?.Length ?? 0, d, body?.Length ?? 0, false);
                return;
            }

            try
            {

            }
            finally
            {
                // where no abort of this thread comes between the two: the host must hear of the end, once
                ended = true;
                HostCallbacks.Flush(request, statusCode, r, reasonPhrase?.Length ?? 0, h, headers?.Length ?? 0, d, body?.Length ?? 0, true);
            }
        }
    }

    /// <summary>
    /// Appends <paramref name="s"/> as the bridge's header block holds a string: its length in chars as two chars, high
    /// half first, then its chars. <c>null</c> is empty.
    /// </summary>
    static void AppendString(StringBuilder b, string? s)
    {
        var length = s?.Length ?? 0;
        b.Append((char)(length >> 16)).Append((char)(length & 0xFFFF)).Append(s);
    }

    public bool IsClientConnected() => HostCallbacks.IsClientConnected(request);

    public void CloseConnection() => HostCallbacks.CloseConnection(request);

}
