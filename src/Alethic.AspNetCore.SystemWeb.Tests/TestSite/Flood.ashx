<%@ WebHandler Language="C#" Class="FloodHandler" %>

using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using System.Web;

/// <summary>
/// Writes 64 KB, or the file in App_Data that its query names, and flushes, count times, asynchronously with how=async. How
/// many have been flushed, and what ended it if not their number, a request is told that names this one's token as outcome.
/// With cache=1 anyone may keep the response, and with a length its head says that it is so long.
/// With how=watch it sends one whole answer, and then goes on until the client has gone, for up to 20 seconds.
/// </summary>
public class FloodHandler : HttpTaskAsyncHandler
{

    static readonly ConcurrentDictionary<string, string> outcomes = new ConcurrentDictionary<string, string>();

    public override async Task ProcessRequestAsync(HttpContext context)
    {
        HttpResponse response = context.Response;
        response.ContentType = "text/plain";

        string outcome = "";
        if (context.Request.QueryString["outcome"] != null)
        {
            outcomes.TryGetValue(context.Request.QueryString["outcome"], out outcome);
            response.Write(outcome);
            return;
        }

        string token = context.Request.QueryString["token"];
        if (context.Request.QueryString["how"] == "watch")
        {
            response.AppendHeader("Content-Length", "8");
            response.Write("answered");
            try
            {
                response.Flush();
            }
            catch (HttpException e)
            {
                outcomes[token] = "ended by 0x" + e.ErrorCode.ToString("X8");
                throw;
            }

            outcomes[token] = "answered";
            for (int i = 0; i < 1000 && response.IsClientConnected; i++)
                await Task.Delay(20);

            outcomes[token] = response.IsClientConnected ? "ended by itself" : "ended as the client has gone";
            return;
        }

        if (context.Request.QueryString["cache"] == "1")
        {
            response.Cache.SetCacheability(HttpCacheability.Public);
            response.Cache.SetMaxAge(TimeSpan.FromMinutes(1));
        }

        if (context.Request.QueryString["length"] != null)
            response.AppendHeader("Content-Length", context.Request.QueryString["length"]);

        int count = int.Parse(context.Request.QueryString["count"]);
        char[] piece = new string('x', 64 * 1024).ToCharArray();
        for (int i = 1; i <= count; i++)
        {
            if (context.Request.QueryString["file"] != null)
                response.TransmitFile(context.Server.MapPath("~/App_Data/" + context.Request.QueryString["file"]));
            else
                response.Write(piece, 0, piece.Length);

            try
            {
                if (context.Request.QueryString["how"] == "async")
                    await response.FlushAsync();
                else
                    response.Flush();
            }
            catch (HttpException e)
            {
                outcomes[token] = "ended by 0x" + e.ErrorCode.ToString("X8");
                throw;
            }

            outcomes[token] = i.ToString();
        }
    }

}
