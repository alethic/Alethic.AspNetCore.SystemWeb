using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// A site broken while it is served, so that its next AppDomain cannot start, and then fixed. Each test has its own
/// copy.
/// </summary>
public sealed class BrokenSiteTests
{

    [Fact]
    public async Task AppDomainThatCannotLoadTheLibraryGets503sBetweenAttemptsUntilFixed()
    {
        // in the .NET Framework side's line and in the host's, which has the host's exception
        await using var host = await SiteHost.StartAsync();
        host.Log.Expect("is in partial trust, which isn't supported");
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/Ping.ashx")).StatusCode);

        // partial trust, in the application's own system.web: the next AppDomain refuses the library, from outside the
        // site's folder
        var file = Path.Combine(host.SitePath, "web.config");
        var original = File.ReadAllText(file);
        File.WriteAllText(file, original.Insert(original.IndexOf("<system.web>", StringComparison.Ordinal) + "<system.web>".Length, "<trust level=\"Medium\" />"));

        await WaitForStatusAsync(host, "/Ping.ashx", status => (int)status >= 500);

        // that attempt failed, so for a while requests get 503 at once rather than each creating another AppDomain
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 20; i++)
            statuses.Add((await host.Client.GetAsync("/Ping.ashx")).StatusCode);

        var list = string.Join(", ", statuses.Select(s => (int)s));
        Assert.All(statuses, s => Assert.True(s is HttpStatusCode.InternalServerError or HttpStatusCode.ServiceUnavailable, $"Statuses: {list}."));
        Assert.True(statuses.Count(s => s == HttpStatusCode.InternalServerError) <= 2, $"Statuses: {list}.");
        Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Error", StringComparison.Ordinal) && entry.Contains("requests get 503"));

        // the failure is answered, not thrown to the server, which would leave the request's state behind for good
        Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains("unhandled exception was thrown by the application"));

        File.WriteAllText(file, original);
        await WaitForStatusAsync(host, "/Ping.ashx", status => status == HttpStatusCode.OK);
    }

    /// <summary>
    /// With a value from the host too, an <c>item</c> of each request's or <c>data</c> of the AppDomain's, which is there again
    /// in the end. Its type is from the application's <c>bin</c>, which ASP.NET puts on an AppDomain's path only once it has
    /// read <c>web.config</c>: until the file is fixed, the type loads nowhere.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("item")]
    [InlineData("data")]
    public async Task UnreadableWebConfigIsAnsweredByAspNetThenGets503sBetweenAttemptsUntilFixed(string? value)
    {
        var written = "";
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            if (value == null)
                return;

            (var order, written) = ValueKinds.FromBin(options.PhysicalPath);
            if (value == "item")
                options.RequestValues["order"] = _ => order;
            else
                options.ApplicationValues["order"] = order;
        });
        host.Log.Expect("ASP.NET could not initialize the application in AppDomain ");
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/Ping.ashx")).StatusCode);

        // an unclosed element: the next AppDomain starts, as the library needs nothing of the site's configuration, but
        // ASP.NET cannot initialize the application, and answers with the error itself
        var file = Path.Combine(host.SitePath, "web.config");
        var original = File.ReadAllText(file);
        File.WriteAllText(file, original.Replace("</system.web>", ""));

        var failed = await WaitForStatusAsync(host, "/Ping.ashx", status => status == HttpStatusCode.InternalServerError);
        Assert.Contains("web.config", await failed.Content.ReadAsStringAsync());
        Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Warning", StringComparison.Ordinal) && entry.Contains("answers its requests with the error"));

        // ASP.NET unloads that AppDomain once it has answered, which takes it a moment, and the next would fail the same
        // way: so for a while requests get 503 at once, rather than each creating another AppDomain
        var appId = host.Log.AppId;
        var created = LogCapture.EntriesFor(appId).Count(entry => entry.Contains(" up for "));
        await WaitForStatusAsync(host, "/Ping.ashx", status => status == HttpStatusCode.ServiceUnavailable);
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 20; i++)
            statuses.Add((await host.Client.GetAsync("/Ping.ashx")).StatusCode);

        var list = string.Join(", ", statuses.Select(s => (int)s));
        Assert.All(statuses, s => Assert.True(s is HttpStatusCode.InternalServerError or HttpStatusCode.ServiceUnavailable, $"Statuses: {list}."));
        Assert.True(statuses.Count(s => s == HttpStatusCode.InternalServerError) <= 2, $"Statuses: {list}.");
        Assert.True(LogCapture.EntriesFor(appId).Count(entry => entry.Contains(" up for ")) - created <= 1, $"AppDomains were created for {list}.");
        Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Warning", StringComparison.Ordinal) && entry.Contains("then requests get 503"));
        Assert.DoesNotContain(host.Log.Entries, entry => entry.Contains("unhandled exception was thrown by the application"));

        File.WriteAllText(file, original);
        await WaitForStatusAsync(host, "/Ping.ashx", status => status == HttpStatusCode.OK);
        if (value != null)
            Assert.Equal(written, Lines.Get(await host.Client.GetStringAsync($"/Values.ashx?{value}=order"), "order"));
    }

    [Fact]
    public async Task CompileErrorIsAnsweredByAspNetUntilFixed()
    {
        await using var host = await SiteHost.StartAsync();
        host.Log.Expect("ASP.NET could not initialize the application in AppDomain ");
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/Ping.ashx")).StatusCode);

        var code = Path.Combine(host.SitePath, "App_Code");
        Directory.CreateDirectory(code);
        var file = Path.Combine(code, "Broken.cs");
        File.WriteAllText(file, "public static class Broken { public static void Run() { Undefined(); } }");

        // the next AppDomain starts, but App_Code doesn't compile: ASP.NET answers with the error itself, as under IIS
        var failed = await WaitForStatusAsync(host, "/Ping.ashx", status => status == HttpStatusCode.InternalServerError);
        Assert.Contains("CS0103", await failed.Content.ReadAsStringAsync());
        Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Warning", StringComparison.Ordinal) && entry.Contains("answers its requests with the error"));

        File.Delete(file);
        await WaitForStatusAsync(host, "/Ping.ashx", status => status == HttpStatusCode.OK);
    }

    /// <summary>
    /// Requests a page until <paramref name="done"/> accepts its status, whatever came before, and returns that
    /// response.
    /// </summary>
    static async Task<HttpResponseMessage> WaitForStatusAsync(SiteHost host, string path, Func<HttpStatusCode, bool> done)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var response = await host.Client.GetAsync(path);
            if (done(response.StatusCode))
                return response;

            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
                Assert.Fail($"{path} did not answer as expected within 30 seconds; it last answered {(int)response.StatusCode}.");

            await Task.Delay(50);
        }
    }

}
