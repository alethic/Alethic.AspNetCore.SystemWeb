using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// A static file that changes while the application that serves it doesn't watch its files.
/// </summary>
static class StaticFileChanges
{

    /// <summary>
    /// App_Code whose <c>AppInitialize</c> has ASP.NET process a request, as an application may to warm up, and writes the
    /// response to <c>App_Data\warm</c>.
    /// </summary>
    const string RequestingAppInitialize = """
        using System.IO;
        using System.Web;
        using System.Web.Hosting;

        public static class WarmUp
        {
            public static void AppInitialize()
            {
                StringWriter response = new StringWriter();
                HttpRuntime.ProcessRequest(new SimpleWorkerRequest("Warm.aspx", "", response));
                File.WriteAllText(Path.Combine(HttpRuntime.AppDomainAppPath, "App_Data", "warm"), response.ToString());
            }
        }
        """;

    /// <summary>
    /// Has <paramref name="site"/>'s start-up code make the application's first request, before the library can have ASP.NET
    /// check the files its output cache has.
    /// </summary>
    public static void RequestAtStart(string site)
    {
        Directory.CreateDirectory(Path.Combine(site, "App_Code"));
        File.WriteAllText(Path.Combine(site, "App_Code", "WarmUp.cs"), RequestingAppInitialize);
        File.WriteAllText(Path.Combine(site, "Warm.aspx"), "<%@ Page Language=\"C#\" %>warm");
    }

    /// <summary>
    /// Checks that the start-up code of <see cref="RequestAtStart"/> got its response.
    /// </summary>
    public static void AssertRequestedAtStart(string site)
    {
        // the whole of what it got, which may be ASP.NET's error page
        var response = File.ReadAllText(Path.Combine(site, "App_Data", "warm"));
        Assert.True(response == "warm", response);
    }

    /// <summary>
    /// Requests a file of <paramref name="site"/>'s, at <paramref name="root"/>, as it changes, and checks that each
    /// version comes whole, and once: a client that has it already gets 304.
    /// </summary>
    public static async Task AreServedAsync(HttpClient client, string root, string site)
    {
        var file = Path.Combine(site, "changing.txt");
        HttpResponseMessage? last = null;

        // longer than the one before, shorter, as long, and empty; each written long ago, as files copied with their times
        // are, and one no later than the one before
        var versions = new (string Content, int Day)[]
        {
            ("the first version", 1),
            ("the second version, which is longer than the first", 2),
            ("the third", 2),
            ("3rd again", 3),
            ("", 4),
            ("one with something in it again", 5),
        };

        foreach (var (content, day) in versions)
        {
            File.WriteAllText(file, content);
            File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, day, 0, 0, 0, DateTimeKind.Utc));

            // as a client asks that has the one before: ASP.NET's output cache, which has that too, must not say it's current
            var response = await GetAsync(client, root, last);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(content, await response.Content.ReadAsStringAsync());
            Assert.Equal(content.Length, response.Content.Headers.ContentLength);
            Assert.Equal(day, response.Content.Headers.LastModified?.UtcDateTime.Day);

            // and the cache has this one now
            Assert.Equal(HttpStatusCode.NotModified, (await GetAsync(client, root, response)).StatusCode);
            Assert.Equal(content, await (await GetAsync(client, root, null)).Content.ReadAsStringAsync());
            last = response;
        }

        File.Delete(file);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(client, root, last)).StatusCode);
    }

    /// <summary>
    /// Requests the file, as a client does that has <paramref name="cached"/>, if one is given.
    /// </summary>
    static async Task<HttpResponseMessage> GetAsync(HttpClient client, string root, HttpResponseMessage? cached)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, root + "changing.txt");
        if (cached != null)
        {
            request.Headers.IfNoneMatch.Add(cached.Headers.ETag!);
            request.Headers.IfModifiedSince = cached.Content.Headers.LastModified;
        }

        return await client.SendAsync(request);
    }

}
