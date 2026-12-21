using System.IO;
using System.Net;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.Extensions.Logging;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What the host's log says of the errors ASP.NET answers requests with: an application's failure at Error, once a minute
/// at most; an error that says the request was at fault at Debug; and nothing of one the application cleared.
/// </summary>
public sealed class ApplicationErrorTests
{

    /// <summary>
    /// A handler that throws.
    /// </summary>
    const string Throwing = "<%@ WebHandler Language=\"C#\" Class=\"Throwing\" %> public class Throwing : System.Web.IHttpHandler { public bool IsReusable { get { return false; } } public void ProcessRequest(System.Web.HttpContext c) { throw new System.InvalidOperationException(\"Thrown by the test.\"); } }";

    /// <summary>
    /// Has <c>Application_Error</c> clear the error of a request with <c>clear=1</c>, and answer it itself.
    /// </summary>
    const string ClearingGlobalAsax = """
        <%@ Application Language="C#" %>
        <script runat="server">
        void Application_Error(object sender, EventArgs e)
        {
            if (Request.QueryString["clear"] == "1")
            {
                Server.ClearError();
                Response.Write("cleared");
            }
        }
        </script>
        """;

    static Task<SiteHost> StartAsync() => SiteHost.StartAsync(configure: options =>
    {
        File.WriteAllText(Path.Combine(options.PhysicalPath, "Throwing.ashx"), Throwing);
        File.WriteAllText(Path.Combine(options.PhysicalPath, "Global.asax"), ClearingGlobalAsax);
    });

    static bool IsAboutAnError(LogCapture.Record record) => record.Category == RequestLog.Category && record.EventId.Id is 219 or 220 or 221;

    /// <summary>
    /// With the application named, and what it threw as the line's exception, as the .NET Framework side has it; the next
    /// failure within the minute only counted, for the line after.
    /// </summary>
    [Fact]
    public async Task FailureIsAnErrorOnceAMinute()
    {
        LogCapture log;
        string site;
        await using (var host = await StartAsync())
        {
            log = host.Log.Expect("failed on GET /Throwing.ashx");
            site = host.SitePath;
            for (var i = 0; i < 2; i++)
                Assert.Equal(HttpStatusCode.InternalServerError, (await host.Client.GetAsync("/Throwing.ashx")).StatusCode);
        }

        var failed = Assert.Single(log.Records, IsAboutAnError);
        Assert.Equal(219, failed.EventId.Id);
        Assert.Equal(LogLevel.Error, failed.Level);
        Assert.StartsWith($"The ASP.NET application for / at {site}", failed.Message);
        Assert.EndsWith(" failed on GET /Throwing.ashx, and answered 500: 1 since the last of these lines.", failed.Message);
        var error = Assert.IsType<FrameworkException>(failed.Exception);
        Assert.Equal("System.InvalidOperationException: Thrown by the test.", error.Message);
        Assert.Contains(" at Throwing.ProcessRequest(", error.ToString());
    }

    /// <summary>
    /// A page that isn't there, say.
    /// </summary>
    [Fact]
    public async Task ErrorOfTheRequestsIsForDebug()
    {
        LogCapture log;
        await using (var host = await StartAsync())
        {
            log = host.Log;
            Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/Missing.aspx")).StatusCode);
        }

        var atFault = Assert.Single(log.Records, IsAboutAnError);
        Assert.Equal(220, atFault.EventId.Id);
        Assert.Equal(LogLevel.Debug, atFault.Level);
        Assert.EndsWith(" answered GET /Missing.aspx with an error that says the request was at fault: 404.", atFault.Message);
        Assert.StartsWith("System.Web.HttpException", Assert.IsType<FrameworkException>(atFault.Exception).Message);
    }

    [Fact]
    public async Task ErrorTheApplicationClearedIsNotLogged()
    {
        LogCapture log;
        await using (var host = await StartAsync())
        {
            log = host.Log;
            Assert.Equal("cleared", await host.Client.GetStringAsync("/Throwing.ashx?clear=1"));
        }

        Assert.DoesNotContain(log.Records, IsAboutAnError);
    }

}
