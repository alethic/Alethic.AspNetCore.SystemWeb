using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// ASP.NET aborts the thread of a request that takes longer than <c>httpRuntime</c>'s <c>executionTimeout</c>, and applications
/// abort some themselves, wherever that is: in the library too, as it waits for a client.
/// </summary>
public sealed class ExecutionTimeoutTests
{

    /// <summary>
    /// A handler that reads the request's body to its end, or sends the file its query names, or else writes until there is
    /// nobody to write to; and says when the thread is aborted. It is synchronous, as ASP.NET only aborts the threads of those.
    /// </summary>
    const string Wait = """
        <%@ WebHandler Language="C#" Class="Wait" %>
        using System.IO;
        using System.Web;

        public class Wait : IHttpHandler
        {
            public bool IsReusable { get { return false; } }

            public void ProcessRequest(HttpContext c)
            {
                string file = c.Request.QueryString["file"];
                try
                {
                    if (c.Request.HttpMethod == "POST")
                        c.Request.GetBufferlessInputStream().CopyTo(Stream.Null);

                    if (file != null)
                    {
                        string path = c.Server.MapPath("~/App_Data/" + file);
                        c.Response.AppendHeader("Content-Length", new FileInfo(path).Length.ToString());
                        c.Response.TransmitFile(path);
                        c.Response.Flush();
                        return;
                    }

                    while (true)
                    {
                        c.Response.Write(new string('x', 64 * 1024));
                        c.Response.Flush();
                    }
                }
                catch (System.Threading.ThreadAbortException)
                {
                    File.WriteAllText(c.Server.MapPath("~/App_Data/aborted" + c.Request.HttpMethod + file), "");
                    throw;
                }
            }
        }
        """;

    [Fact]
    public async Task ThreadAbortedAsItWaitsForAClientTakesNothingWithIt()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            File.WriteAllText(Path.Combine(site, "Wait.ashx"), Wait);

            // not in effect with debug on
            var config = Path.Combine(site, "web.config");
            File.WriteAllText(config, File.ReadAllText(config)
                .Replace("<compilation debug=\"true\"", "<compilation debug=\"false\"")
                .Replace("<httpRuntime targetFramework=\"4.8\" />", "<httpRuntime targetFramework=\"4.8\" executionTimeout=\"1\" />"));

            app.Use((context, next) =>
            {
                // the server would give up on these clients sooner than ASP.NET, which looks every 15 seconds
                context.Features.Get<IHttpMinRequestBodyDataRateFeature>()!.MinDataRate = null;
                context.Features.Get<IHttpMinResponseDataRateFeature>()!.MinDataRate = null;
                return next();
            });
            app.MapSystemWeb("/", site);
        });

        // which the host's log has as the application's failure, as ASP.NET answers with 500
        host.Log.Expect("Request timed out.");
        var appDomain = Lines.Get(await host.Client.GetStringAsync("/Echo.aspx"), "appDomain");
        using var reader = await RawConnection.OpenAsync(host.Address, slow: true);
        await reader.SendAsync("GET /Wait.ashx HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        using var sender = await RawConnection.OpenAsync(host.Address);
        await sender.SendAsync("POST /Wait.ashx HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\nContent-Length: 200000\r\n\r\n" + new string('x', 100_000));

        const int FileLength = 30_000_000;
        var data = Path.Combine(host.SitePath, "App_Data");
        File.WriteAllBytes(Path.Combine(data, "file"), new byte[FileLength]);
        using var downloader = await RawConnection.OpenAsync(host.Address, slow: true);
        await downloader.SendAsync("GET /Wait.ashx?file=file HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

        var stopwatch = Stopwatch.StartNew();
        while (new[] { "abortedGET", "abortedPOST", "abortedGETfile" }.Any(name => !File.Exists(Path.Combine(data, name))))
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(60), "After 60 seconds ASP.NET had not aborted them all.");
            await Task.Delay(100);
        }

        // each gets what ASP.NET makes of it, and others are served as ever. The sender gets to send the rest, which is dropped
        await sender.SendAsync(new string('x', 100_000));
        var refused = await sender.ReadAsync(null);
        Assert.StartsWith("HTTP/1.1 500 ", refused);
        Assert.Contains("Request timed out.", refused);
        Assert.StartsWith("HTTP/1.1 200 ", await reader.ReadAsync(null));

        // the file, though ASP.NET then adds an error page to it, as under IIS
        var file = await downloader.ReadAsync(null);
        Assert.StartsWith("HTTP/1.1 200 ", file);
        Assert.Equal(FileLength, file.Length - file.IndexOf("\r\n\r\n", StringComparison.Ordinal) - 4);
        Assert.Equal(appDomain, Lines.Get(await host.Client.GetStringAsync("/Echo.aspx"), "appDomain"));
    }

#if !NET

    /// <summary>
    /// A handler that reads the request's body a byte at a time, so it is in the library most of the time, until a timer aborts
    /// its thread.
    /// </summary>
    const string Aborted = """
        <%@ WebHandler Language="C#" Class="Aborted" %>
        using System;
        using System.IO;
        using System.Threading;
        using System.Web;

        public class Aborted : IHttpHandler
        {
            public bool IsReusable { get { return false; } }

            public void ProcessRequest(HttpContext c)
            {
                Thread thread = Thread.CurrentThread;
                Stream body = c.Request.GetBufferlessInputStream();
                using (new Timer(delegate { thread.Abort(); }, null, int.Parse(c.Request.QueryString["after"]), Timeout.Infinite))
                    while (body.ReadByte() >= 0)
                        ;
            }
        }
        """;

    /// <summary>
    /// In a .NET Framework host both sides are the same runtime's, so an abort would strike the host's code as it does the
    /// application's. It has to wait until a call to the host has returned.
    /// </summary>
    [Fact]
    public async Task AbortStrikesNoneOfTheHostsCode()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            File.WriteAllText(Path.Combine(site, "Aborted.ashx"), Aborted);
            app.MapSystemWeb("/", site, options => options.UploadReadAheadSize = 0);
        });

        var answers = await Task.WhenAll(Enumerable.Range(0, 60).Select(async i =>
        {
            using var connection = await RawConnection.OpenAsync(host.Address);
            await connection.SendAsync($"POST /Aborted.ashx?after={10 + i} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\nContent-Length: 3000000\r\n\r\n" + new string('x', 3_000_000));
            return await connection.ReadAsync(null);
        }));

        Assert.All(answers, answer => Assert.StartsWith("HTTP/1.1 500 ", answer));
        Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains(" for ASP.NET failed;"));
    }

#endif

}
