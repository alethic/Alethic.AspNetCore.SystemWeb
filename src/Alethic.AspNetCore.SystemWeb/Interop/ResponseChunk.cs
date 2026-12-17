namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// What ASP.NET produced at one flush, copied out of the .NET Framework side's memory; or ASP.NET closing the
/// connection.
/// </summary>
sealed class ResponseChunk
{

    /// <summary>
    /// The status code, on the first flush only; <c>0</c> after.
    /// </summary>
    public int StatusCode;

    /// <summary>
    /// The reason phrase, on the first flush only, if ASP.NET's status description can be one.
    /// </summary>
    public string? Reason;

    /// <summary>
    /// Alternating header names and values, on the first flush only.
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
    /// Whether ASP.NET has finished the request.
    /// </summary>
    public bool End;

    /// <summary>
    /// Whether this is ASP.NET's <c>Response.Close()</c>, which then carries nothing else: it comes after the flushes
    /// before it.
    /// </summary>
    public bool Close;

}
