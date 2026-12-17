using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// How long an application that recycles overlapped waits for ASP.NET to create its next AppDomain, when that may never be
/// done.
/// </summary>
[Collection(typeof(SerialCollection))]
public sealed class OverlappedCreationTests : OverlappedTests
{

    /// <summary>
    /// App_Code that opens a file no other AppDomain may have open, as ASP.NET creates one, and waits until it can.
    /// </summary>
    const string OneAtATime = """
        using System.IO;
        using System.Web.Hosting;

        public static class OneAtATime
        {
            static FileStream held;

            public static void AppInitialize()
            {
                string data = Path.Combine(HostingEnvironment.ApplicationPhysicalPath, "App_Data");
                while (held == null)
                {
                    try { held = new FileStream(Path.Combine(data, "held"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                    catch (IOException) { File.WriteAllText(Path.Combine(data, "waiting"), ""); System.Threading.Thread.Sleep(20); }
                }
            }
        }
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewAppDomainThatWaitsForTheOldOneGetsWhatItWaitsFor(bool offline)
    {
        Write("App_Code/OneAtATime.cs", OneAtATime);
        await using var host = await StartAsync(options => options.OverlapTimeout = offline ? options.OverlapTimeout : TimeSpan.FromSeconds(3));
        Greet("hello from web.config", "edited");
        await WaitForAsync(() => File.Exists(Data("waiting")), "another AppDomain waiting for the file");
        Assert.Equal("hello from web.config", Lines.Get(await GetStateAsync(host), "greeting"));

        // no request gets an error: the first that finds the old one gone waits for the new
        if (offline)
        {
            Write("App_Offline.htm", "gone fishing");
            await WaitForAsync(() => CountLogged("is to be offline") == 1, "the application going offline", seconds: 3);
            await WaitForStatusAsync(host, HttpStatusCode.ServiceUnavailable, "gone fishing");
        }
        else
        {
            await WaitForStateAsync(host, state => Lines.Get(state, "greeting") == "edited");
            Assert.Equal(1, CountLogged("it may hold what the new one waits for"));
        }

        Assert.Equal(2, CountLoggedOfAppDomains(" up for / "));
        Assert.Equal(0, CountLogged(Failed));
    }

    [Fact]
    public async Task OldAppDomainServesHoweverLongAnotherApplicationTakes()
    {
        // whose file this test has
        var other = SiteHost.CopySite();
        try
        {
            Directory.CreateDirectory(Path.Combine(other, "App_Code"));
            File.WriteAllText(Path.Combine(other, "App_Code", "OneAtATime.cs"), OneAtATime);
            var held = new FileStream(Path.Combine(other, "App_Data", "held"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            await using var host = await SiteHost.StartAsync((app, _) =>
            {
                app.MapSystemWeb("/other", other, options => options.StartImmediately = false);
                app.MapSystemWeb("/", Site, options =>
                {
                    options.Recycling = SystemWebRecycling.Overlapped;
                    options.OverlapTimeout = TimeSpan.FromSeconds(2);
                });
            }, log: Log);

            try
            {
                await GetStateAsync(host);
                var request = host.Client.GetAsync("/other/static.html");
                await WaitForAsync(() => File.Exists(Path.Combine(other, "App_Data", "waiting")), "the other application waiting for the file");

                // ASP.NET creates one at a time, so the next can't be what the new one waits for the old one to let go of
                Greet("hello from web.config", "edited");
                for (var stopwatch = Stopwatch.StartNew(); stopwatch.Elapsed < TimeSpan.FromSeconds(6);)
                {
                    Assert.Equal("hello from web.config", Lines.Get(await GetStateAsync(host), "greeting"));
                    await Task.Delay(100);
                }

                held.Dispose();
                Assert.Equal(HttpStatusCode.OK, (await request).StatusCode);
                await WaitForStateAsync(host, state => Lines.Get(state, "greeting") == "edited");
                Assert.Equal(0, CountLogged("it may hold what the new one waits for"));
                Assert.Equal(0, CountLogged(Failed));
            }
            finally
            {
                // or the host would never stop
                held.Dispose();
            }
        }
        finally
        {
            SiteHost.Delete(other);
        }
    }

}
