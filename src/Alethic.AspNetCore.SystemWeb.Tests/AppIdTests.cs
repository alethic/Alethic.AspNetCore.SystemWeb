using System.Net.Http;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The app ID ASP.NET runs an application's AppDomains under. As under IIS, an application keeps one for its life, and
/// gets the same one in a later host, so ASP.NET keeps its compiled output in the same folder of Temporary ASP.NET Files.
/// A recycle keeping it is among the <see cref="RecycleTests"/>.
/// </summary>
public sealed class AppIdTests
{

    [Fact]
    public async Task LaterHostOnTheSameFolderAndPathGetsTheSameAppId()
    {
        var site = SiteHost.CopySite();
        try
        {
            var first = await EchoAsync(site, "/legacy");
            var second = await EchoAsync(site, "/legacy");

            // the same folder and path written otherwise: Windows paths and virtual paths ignore case
            var third = await EchoAsync(site.ToUpperInvariant(), "/LEGACY");

            Assert.NotEqual(Lines.Get(first, "appDomain"), Lines.Get(second, "appDomain"));
            Assert.Equal(Lines.Get(first, "appId"), Lines.Get(second, "appId"));
            Assert.Equal(Lines.Get(first, "codegenDir"), Lines.Get(second, "codegenDir"));
            Assert.Equal(Lines.Get(first, "appId"), Lines.Get(third, "appId"));
            Assert.Matches(Unnumbered("/legacy"), Lines.Get(first, "appId"));
        }
        finally
        {
            SiteHost.Delete(site);
        }
    }

    [Fact]
    public async Task ApplicationsOnDifferentFoldersGetDifferentAppIds()
    {
        var site = SiteHost.CopySite();
        var other = SiteHost.CopySite();
        try
        {
            // the same virtual path, a site per host name say, so only the folders differ; each keeps its ID in a later host
            var first = await AppIdsAsync(site, other);
            var second = await AppIdsAsync(site, other);

            // neither numbered: the folders alone tell them apart, as they must in different processes, where nothing
            // numbers them
            Assert.Matches(Unnumbered(""), first.Site);
            Assert.Matches(Unnumbered(""), first.Other);
            Assert.NotEqual(first.Site, first.Other);
            Assert.Equal(first, second);
        }
        finally
        {
            SiteHost.Delete(site);
            SiteHost.Delete(other);
        }
    }

    [Fact]
    public async Task SecondApplicationOnTheSameFolderAndPathGetsItsOwnAppId()
    {
        var site = SiteHost.CopySite();
        try
        {
            // two applications on one folder and path at once would share AppDomains under one ID: the later gets its own,
            // the same in a later host. The one in the branch is mapped first
            var first = await AppIdsAsync(site, site);
            var second = await AppIdsAsync(site, site);

            Assert.Matches(Unnumbered(""), first.Other);
            Assert.Equal(first.Other + "-2", first.Site);
            Assert.Equal(first, second);
        }
        finally
        {
            SiteHost.Delete(site);
        }
    }

    /// <summary>
    /// The pattern of an app ID with no number after its hash, for an application at <paramref name="virtualPath"/>, or
    /// at <c>/</c> for <c>""</c>.
    /// </summary>
    static string Unnumbered(string virtualPath) => "^SystemWeb/[0-9a-f]{8}" + virtualPath + "$";

    /// <summary>
    /// What <c>Echo.aspx</c> says in a host that serves <paramref name="site"/> at <paramref name="virtualPath"/>, and is
    /// then stopped.
    /// </summary>
    static async Task<string> EchoAsync(string site, string virtualPath)
    {
        await using var host = await SiteHost.StartAsync((app, _) => app.MapSystemWeb(virtualPath, site));
        return await host.Client.GetStringAsync(virtualPath + "/Echo.aspx");
    }

    /// <summary>
    /// The app IDs of two applications at <c>/</c> in one host, <paramref name="other"/> for the requests with an
    /// <c>X-Other</c> header and <paramref name="site"/> for the rest; the host is then stopped.
    /// </summary>
    static async Task<(string? Site, string? Other)> AppIdsAsync(string site, string other)
    {
        await using var host = await SiteHost.StartAsync((app, _) =>
        {
            app.MapWhen(context => context.Request.Headers.ContainsKey("X-Other"), branch => branch.MapSystemWeb("/", other));
            app.MapSystemWeb("/", site);
        });

        var request = new HttpRequestMessage(HttpMethod.Get, "/Echo.aspx");
        request.Headers.Add("X-Other", "1");
        var response = await host.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        return (Lines.Get(await host.Client.GetStringAsync("/Echo.aspx"), "appId"), Lines.Get(await response.Content.ReadAsStringAsync(), "appId"));
    }

}
