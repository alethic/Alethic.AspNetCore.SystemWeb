using System;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// A request as the host received it, read out of the bridge's native memory.
/// </summary>
sealed class SystemWebRequest
{

    /// <summary>
    /// HTTP method, for example <c>GET</c>.
    /// </summary>
    public string Method = "";

    /// <summary>
    /// Decoded path including the application's virtual path and any path info, for example <c>/app/Echo.aspx/extra</c>.
    /// </summary>
    public string Path = "/";

    /// <summary>
    /// Query string as sent, without the leading <c>?</c>.
    /// </summary>
    public string QueryString = "";

    /// <summary>
    /// Path and query as sent, the path in canonical form, for example <c>/app/Echo.aspx/extra?a=1</c>.
    /// </summary>
    public string RawUrl = "/";

    /// <summary>
    /// Protocol, for example <c>HTTP/1.1</c>.
    /// </summary>
    public string Protocol = "HTTP/1.1";

    public bool IsHttps;

    public string LocalAddress = "127.0.0.1";

    public int LocalPort;

    public string RemoteAddress = "127.0.0.1";

    public int RemotePort;

    /// <summary>
    /// Request header names, parallel to <see cref="HeaderValues"/>.
    /// </summary>
    public string[] HeaderNames = [];

    /// <summary>
    /// Request header values, parallel to <see cref="HeaderNames"/>.
    /// </summary>
    public string[] HeaderValues = [];

    /// <summary>
    /// Names of the server variables the host knows the values of, parallel to <see cref="VariableValues"/>.
    /// </summary>
    public string[] VariableNames = [];

    /// <summary>
    /// Values of server variables, parallel to <see cref="VariableNames"/>.
    /// </summary>
    public string[] VariableValues = [];

    /// <summary>
    /// The access token of the Windows account that signed in, or zero if none did. The handle is the host's, and good
    /// until the call that brought the request returns.
    /// </summary>
    public IntPtr UserToken;

    /// <summary>
    /// The client's certificate, DER-encoded, or <c>null</c> if it has none.
    /// </summary>
    public byte[]? ClientCertificate;

    /// <summary>
    /// The names of the host's values for the request, parallel to <see cref="Values"/>: what ASP.NET puts in the request's
    /// <c>HttpContext.Items</c>.
    /// </summary>
    public string[] ValueNames = [];

    /// <summary>
    /// The host's values for the request, parallel to <see cref="ValueNames"/>. What came through BinaryFormatter is a
    /// <c>NativeValueReader.Serialized</c> until <see cref="SystemWebWorkerRequest"/> deserializes it, which drops them all
    /// if ASP.NET could not initialize the application.
    /// </summary>
    public object[] Values = [];

    /// <summary>
    /// The first part of the request's body, all of a small one, which the host has read; or <c>null</c> for a request
    /// without one.
    /// </summary>
    public byte[]? Body;

    /// <summary>
    /// Whether <see cref="Body"/> is all of it: the rest the host reads when asked to.
    /// </summary>
    public bool IsBodyWhole = true;

    /// <summary>
    /// The length of the body, with what is yet to be read; -1 if the client didn't say.
    /// </summary>
    public long BodyLength;

}
