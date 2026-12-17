<%@ WebHandler Language="C#" Class="SteppedHandler" %>

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Web;

/// <summary>
/// Writes a line and flushes, a number of times, and before each next line waits for the client to say it has read
/// the last: a request with the same token and release=1. A client that reads every line before it lets the next be
/// written is getting the response incrementally; a buffered response could not deliver the first line before the last.
/// </summary>
public class SteppedHandler : IHttpHandler
{

    // by token; each request adds its token's semaphore if it isn't there yet, so neither has to come first
    static readonly ConcurrentDictionary<string, SemaphoreSlim> steps = new ConcurrentDictionary<string, SemaphoreSlim>();

    public bool IsReusable
    {
        get { return false; }
    }

    public void ProcessRequest(HttpContext context)
    {
        string token = context.Request.QueryString["token"];
        SemaphoreSlim step = steps.GetOrAdd(token, key => new SemaphoreSlim(0));

        context.Response.ContentType = "text/plain";
        if (context.Request.QueryString["release"] == "1")
        {
            step.Release();
            return;
        }

        int count = int.Parse(context.Request.QueryString["count"] ?? "4");
        try
        {
            for (int i = 1; i <= count; i++)
            {
                // '\n' alone: after a '\r', a reader waits for the next character to see whether it is a '\n'
                context.Response.Write("chunk " + i + "\n");
                context.Response.Flush();

                // a starved thread pool only delays the release; a response held back until its end never gets one
                if (i < count && !step.Wait(TimeSpan.FromSeconds(30)))
                {
                    context.Response.Write("timeout " + i + "\n");
                    return;
                }
            }
        }
        finally
        {
            SemaphoreSlim removed;
            steps.TryRemove(token, out removed);
        }
    }

}
