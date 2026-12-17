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
    /// The entire request body, or <c>null</c> when there is none.
    /// </summary>
    public byte[]? Body;

}
