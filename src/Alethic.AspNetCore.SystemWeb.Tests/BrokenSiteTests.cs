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
    public async Task UnreadableWebConfigGets503sBetweenAttemptsUntilFixed()
    {
        await using var host = await SiteHost.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/Ping.ashx")).StatusCode);

        // an unclosed element: the next AppDomain fails before ASP.NET has looked in bin
        var file = Path.Combine(host.SitePath, "web.config");
        var original = File.ReadAllText(file);
        File.WriteAllText(file, original.Replace("</system.web>", ""));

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

    [Fact]
    public async Task CompileErrorIsAnsweredByAspNetUntilFixed()
    {
        await using var host = await SiteHost.StartAsync();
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
