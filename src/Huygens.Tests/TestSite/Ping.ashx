<%@ WebHandler Language="C#" Class="PingHandler" %>

using System.Web;

/// <summary>
/// The smallest possible trip through the ASP.NET pipeline, for the throughput numbers.
/// </summary>
public class PingHandler : IHttpHandler
{

    public bool IsReusable
    {
        get { return true; }
    }

    public void ProcessRequest(HttpContext context)
    {
        context.Response.ContentType = "text/plain";
        context.Response.Write("pong");
    }

}
