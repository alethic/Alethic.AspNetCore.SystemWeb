using System;
using System.Text;

namespace Huygens.SystemWeb.Interop
{

    /// <summary>
    /// Hands a response to the host through the native callbacks, for one request. The arrays passed stay pinned for the
    /// duration of each call, and the host copies what it needs before returning.
    /// </summary>
    sealed unsafe class NativeResponseSink : IResponseSink
    {

        readonly long request;

        public NativeResponseSink(long request)
        {
            this.request = request;
        }

        public void Flush(int statusCode, string? reasonPhrase, string[]? headerNames, string[]? headerValues, byte[]? body, bool endOfRequest)
        {
            string? headers = null;
            if (statusCode != 0 && headerNames != null && headerValues != null)
            {
                var b = new StringBuilder();
                for (var i = 0; i < headerNames.Length; i++)
                    b.Append(headerNames[i]).Append('\0').Append(headerValues[i]).Append('\0');

                headers = b.ToString();
            }

            fixed (char* r = reasonPhrase)
            fixed (char* h = headers)
            fixed (byte* d = body)
                HostCallbacks.Flush(request, statusCode, r, reasonPhrase?.Length ?? 0, h, headers?.Length ?? 0, d, body?.Length ?? 0, endOfRequest);
        }

        public bool IsClientConnected() => HostCallbacks.IsClientConnected(request);

        public void CloseConnection() => HostCallbacks.CloseConnection(request);

    }

}
