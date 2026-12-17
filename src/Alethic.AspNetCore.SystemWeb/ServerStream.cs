using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// Tells the server's own streams from those that middleware has put in their place, to compress, cache or log what passes,
/// say. The server's come from the same assembly as the request and the response they belong to.
/// </summary>
static class ServerStream
{

    /// <summary>
    /// Whether the application reads the request's body straight from the server.
    /// </summary>
    public static bool IsRequestBody(HttpContext context) =>
        context.Request.Body.GetType().Assembly == context.Features.Get<IHttpRequestFeature>()?.GetType().Assembly;

    /// <summary>
    /// Whether the response goes straight to the server.
    /// </summary>
    public static bool IsResponseBody(HttpContext context) =>
        context.Response.Body.GetType().Assembly == context.Features.Get<IHttpResponseFeature>()?.GetType().Assembly;

}
