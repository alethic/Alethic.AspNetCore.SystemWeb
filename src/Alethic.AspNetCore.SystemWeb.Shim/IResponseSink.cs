namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Receives what ASP.NET produces for one request.
/// </summary>
interface IResponseSink
{

    /// <summary>
    /// Sends what ASP.NET produced since the last flush. Sends nothing once a call has carried the end of the request.
    /// </summary>
    /// <param name="statusCode">
    /// The status code, on the first call only; <c>0</c> once the head is sent; negative, with
    /// <paramref name="endOfRequest"/>, for a response that could not be handed over, whose output is incomplete.
    /// </param>
    /// <param name="reasonPhrase">The reason phrase, on the first call only.</param>
    /// <param name="headerNames">Response header names, on the first call only.</param>
    /// <param name="headerValues">Response header values, on the first call only.</param>
    /// <param name="body">Body bytes, or <c>null</c>.</param>
    /// <param name="endOfRequest">Whether ASP.NET has finished the request.</param>
    void Flush(int statusCode, string? reasonPhrase, string[]? headerNames, string[]? headerValues, byte[]? body, bool endOfRequest);

    bool IsClientConnected();

    /// <summary>
    /// ASP.NET's <c>Response.Close()</c>: takes effect after the flushes before it.
    /// </summary>
    void CloseConnection();

}
