<%@ WebHandler Language="C#" Class="ChunkedHandler" %>

using System;
using System.Threading;
using System.Web;

/// <summary>
/// Writes a line, flushes and sleeps, a number of times. A client that sees the lines arrive one by one is getting
/// the response incrementally.
/// </summary>
public class ChunkedHandler : IHttpHandler
{

    public bool IsReusable
    {
        get { return false; }
    }

    public void ProcessRequest(HttpContext context)
    {
        int count = int.Parse(context.Request.QueryString["count"] ?? "5");
        int delay = int.Parse(context.Request.QueryString["delay"] ?? "500");

        context.Response.ContentType = "text/plain";
        for (int i = 1; i <= count; i++)
        {
            context.Response.Write("chunk " + i + " written at " + DateTime.Now.ToString("HH:mm:ss.fff") + "\n");
            context.Response.Flush();
            if (i < count)
                Thread.Sleep(delay);
        }
    }

}
