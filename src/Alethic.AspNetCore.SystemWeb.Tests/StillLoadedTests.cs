using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// An AppDomain that ASP.NET has begun to unload, and that stays, as ASP.NET waits for an asynchronous request of its own,
/// which no call of the host's is in. Not beside other tests: how long the log waits to say so is the process's.
/// </summary>
[Collection(typeof(SerialCollection))]
public sealed class StillLoadedTests
{

    /// <summary>
    /// A handler that writes <c>App_Data\begun</c>, then waits for <c>App_Data\go</c> without holding a thread, and says
    /// which AppDomain it ran in.
    /// </summary>
    const string Pending = """
        <%@ WebHandler Language="C#" Class="Pending" %>
        using System;
        using System.IO;
        using System.Threading.Tasks;
        using System.Web;

        public class Pending : HttpTaskAsyncHandler
        {
            public override async Task ProcessRequestAsync(HttpContext context)
            {
                string data = context.Server.MapPath("~/App_Data");
                File.WriteAllText(Path.Combine(data, "begun"), "");
                while (!File.Exists(Path.Combine(data, "go")))
                    await Task.Delay(20);

                context.Response.Write("appDomain: " + AppDomain.CurrentDomain.Id + " " + HttpRuntime.AppDomainId);
            }
        }
        """;

    [Fact]
    public async Task AppDomainThatStaysForARequestOfItsOwnIsReported()
    {
        var after = HostBridge.StillLoadedAfter;
        HostBridge.StillLoadedAfter = TimeSpan.FromSeconds(2);
        try
        {
            await using var host = await SiteHost.StartAsync();
            var data = Path.Combine(host.SitePath, "App_Data");
            File.WriteAllText(Path.Combine(host.SitePath, "Pending.ashx"), Pending);
            var before = Lines.Get(await host.Client.GetStringAsync("/Echo.aspx"), "appDomain");
            using var client = host.CreateClient();
            var pending = client.GetStringAsync("/Pending.ashx");
            await WaitUntilAsync(() => File.Exists(Path.Combine(data, "begun")), "The request did not begin");

            // ASP.NET begins to unload the AppDomain, and then waits for the request, which the host's call has left
            var config = Path.Combine(host.SitePath, "web.config");
            File.WriteAllText(config, File.ReadAllText(config).Replace("hello from web.config", "edited"));
            await WaitUntilAsync(() => host.Log.Entries.Any(entry => entry.StartsWith("Warning Alethic.AspNetCore.SystemWeb.Applications: The ASP.NET AppDomain for / at ", StringComparison.Ordinal) && entry.Contains(" is still loaded, with all it holds, though no call into it runs")), "The log did not say that the AppDomain stays");

            File.WriteAllText(Path.Combine(data, "go"), "");
            Assert.Equal(before, Lines.Get(await pending, "appDomain"));
            await WaitUntilAsync(() => host.Log.Entries.Any(entry => entry.StartsWith("Information Alethic.AspNetCore.SystemWeb.Applications: The ASP.NET AppDomain for / at ", StringComparison.Ordinal) && entry.Contains(") has unloaded, ")), "The log did not say that the AppDomain unloaded");
        }
        finally
        {
            HostBridge.StillLoadedAfter = after;
        }
    }

    static async Task WaitUntilAsync(Func<bool> condition, string failure)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
                Assert.Fail(failure + " within 30 seconds.");

            await Task.Delay(50);
        }
    }

}
