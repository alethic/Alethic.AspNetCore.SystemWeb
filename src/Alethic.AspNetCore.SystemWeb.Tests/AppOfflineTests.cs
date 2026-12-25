using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// A site partway through a deployment, with an <c>App_Offline.htm</c> in its folder and its <c>bin</c> emptied, whose host
/// gives it a value of a type from there: an <c>item</c> of each request's, or <c>data</c> of the AppDomain's. Until the
/// library is back, the type loads nowhere. On .NET 10 the value is a string, which needs no library: see
/// <see cref="ValueKinds.FromBin"/>. Each test has its own copy.
/// </summary>
public sealed class AppOfflineTests
{

    const string Content = "gone fishing";

    [Theory]
    [InlineData("item")]
    [InlineData("data")]
    public async Task IsServedOnceTheLibraryOfAValueIsGone(string value)
    {
        var written = "";
        await using var host = await SiteHost.StartAsync(configure: options => written = Give(options, value));
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/Ping.ashx")).StatusCode);

        File.WriteAllText(AppOffline(host.SitePath), Content);
        await WaitForStatusAsync(host, "/Ping.ashx", HttpStatusCode.ServiceUnavailable);

        // the next AppDomain comes with a request, so without the library, and answers as the last did
        var created = CountCreated(host);
        EmptyBin(host.SitePath);
        var stopwatch = Stopwatch.StartNew();
        while (CountCreated(host) == created)
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), "No other AppDomain came up within 30 seconds.");
            await Task.Delay(50);
            await AssertOfflineAsync(host);
        }

        await AssertServesOnceDeployedAsync(host, value, written);
    }

    /// <summary>
    /// The host starts partway through the deployment, and has the AppDomain created before there is a request.
    /// </summary>
    [Theory]
    [InlineData("item", SystemWebRecycling.OnChange)]
    [InlineData("data", SystemWebRecycling.OnChange)]
    [InlineData("data", SystemWebRecycling.Overlapped)]
    [InlineData("data", SystemWebRecycling.Never)]
    public async Task IsServedByAHostThatStartsWithoutTheLibraryOfAValue(string value, SystemWebRecycling recycling)
    {
        var written = "";
        await using var host = await SiteHost.StartAsync(configure: options => written = GiveOffline(options, value, recycling));
        await AssertOfflineAsync(host);
        await AssertServesOnceDeployedAsync(host, value, written);
    }

    /// <summary>
    /// The deployment ends between an AppDomain's creation and its first request, and nothing has ASP.NET unload the AppDomain
    /// for it: having gone without the value, the application must not run there.
    /// </summary>
    [Fact]
    public async Task ApplicationNeverRunsWithoutItsValueThoughTheFileGoesBeforeTheFirstRequest()
    {
        var written = "";
        await using var host = await SiteHost.StartAsync(configure: options => written = GiveOffline(options, "data", SystemWebRecycling.Never));
        await AssertServesOnceDeployedAsync(host, "data", written);
    }

    /// <summary>
    /// ASP.NET may have looked for the file as it created the AppDomain, for a request that the application's start-up code
    /// makes. That is no failure to start either.
    /// </summary>
    [Fact]
    public async Task IsServedByAHostThatStartsThoughTheStartUpCodeMadeARequest()
    {
        var written = "";
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            StaticFileChanges.RequestAtStart(options.PhysicalPath);
            written = GiveOffline(options, "data", SystemWebRecycling.OnChange);
        });

        await AssertOfflineAsync(host);
        await AssertServesOnceDeployedAsync(host, "data", written);
    }

#if !NET
    /// <summary>
    /// With an <c>App_Offline.htm</c> that ASP.NET doesn't take the application offline for, as the AppDomain has had its first
    /// request, or as the file is larger than the megabyte it takes, the application runs. No request goes to it without a value
    /// that the host gave and the AppDomain couldn't read. The tests have no such value on .NET 10.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValueFailsItsRequestWhereAspNetIgnoresTheFile(bool tooLarge)
    {
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            options.Recycling = SystemWebRecycling.Never;
            options.RequestValues["order"] = context => context.Request.Query.ContainsKey("item") ? new StandIn("Shop.Order", "Shop") : null;
            if (tooLarge)
                File.WriteAllText(AppOffline(options.PhysicalPath), new string(' ', 1024 * 1024 + 1));
        });
        host.Log.Expect("The request value \"order\" couldn't be deserialized in ASP.NET's AppDomain");
        if (!tooLarge)
        {
            Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/Ping.ashx")).StatusCode);
            File.WriteAllText(AppOffline(host.SitePath), Content);
        }

        for (var i = 0; i < 2; i++)
        {
            var failed = await host.Client.GetAsync("/Values.ashx?item=order");
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Equal("", await failed.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/Ping.ashx")).StatusCode);
        }
    }
#endif

    /// <summary>
    /// Has the host give the application a value of a type from its <c>bin</c>, and returns what <c>Values.ashx</c> writes of it.
    /// </summary>
    static string Give(SystemWebApplicationOptions options, string value)
    {
        var (order, written) = ValueKinds.FromBin(options.PhysicalPath);
        if (value == "item")
            options.RequestValues["order"] = _ => order;
        else
            options.ApplicationValues["order"] = order;

        return written;
    }

    /// <summary>
    /// As <see cref="Give"/>, with the site partway through the deployment.
    /// </summary>
    static string GiveOffline(SystemWebApplicationOptions options, string value, SystemWebRecycling recycling)
    {
        options.Recycling = recycling;
        var written = Give(options, value);
        EmptyBin(options.PhysicalPath);
        File.WriteAllText(AppOffline(options.PhysicalPath), Content);
        return written;
    }

    static string AppOffline(string site) => Path.Combine(site, "App_Offline.htm");

    static void EmptyBin(string site)
    {
        foreach (var file in Directory.GetFiles(Path.Combine(site, "bin")))
            File.Delete(file);
    }

    /// <summary>
    /// How many AppDomains have come up for the application.
    /// </summary>
    static int CountCreated(SiteHost host) => LogCapture.EntriesFor(host.Log.AppId).Count(entry => entry.Contains(" up for "));

    static async Task AssertOfflineAsync(SiteHost host)
    {
        var response = await host.Client.GetAsync("/Ping.ashx");
        Assert.Equal($"503: {Content}", $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    /// <summary>
    /// Ends the deployment, which puts the library back and takes the file away last. The first request that the application
    /// answers after that finds the value.
    /// </summary>
    static async Task AssertServesOnceDeployedAsync(SiteHost host, string value, string written)
    {
        ValueKinds.FromBin(host.SitePath);
        File.Delete(AppOffline(host.SitePath));
        var response = await WaitForStatusAsync(host, $"/Values.ashx?{value}=order", HttpStatusCode.OK);
        Assert.Equal(written, Lines.Get(await response.Content.ReadAsStringAsync(), "order"));
    }

    /// <summary>
    /// Requests a page until the answer has <paramref name="status"/>, whatever came before, and returns that response.
    /// </summary>
    static async Task<HttpResponseMessage> WaitForStatusAsync(SiteHost host, string path, HttpStatusCode status)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var response = await host.Client.GetAsync(path);
            if (response.StatusCode == status)
                return response;

            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
                Assert.Fail($"{path} did not answer with {(int)status} within 30 seconds; it last answered {(int)response.StatusCode}.");

            await Task.Delay(50);
        }
    }

}
