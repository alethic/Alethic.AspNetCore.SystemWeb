using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What the old AppDomain of an application that recycles overlapped serves, on files that are no longer its own, while the
/// next starts; and that the next has what is new in them.
/// </summary>
public sealed class HeldAppDomainTests : OverlappedTests
{

    /// <summary>
    /// A handler that answers once there is no <c>App_Data\hold</c>: for a new AppDomain to have compiled what it was asked
    /// for before, and not to take over yet.
    /// </summary>
    const string Hold = "<%@ WebHandler Language=\"C#\" Class=\"Hold\" %> public class Hold : System.Web.IHttpHandler { public bool IsReusable { get { return false; } } public void ProcessRequest(System.Web.HttpContext c) { while (System.IO.File.Exists(c.Server.MapPath(\"~/App_Data/hold\"))) System.Threading.Thread.Sleep(20); } }";

    static string Resources(string title) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <root>
          <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
          <resheader name="version"><value>2.0</value></resheader>
          <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
          <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
          <data name="Title" xml:space="preserve"><value>{title}</value></data>
        </root>
        """;

    static async Task<string?> GetAsync(SiteHost host, string url, string key) => Lines.Get(await host.Client.GetStringAsync(url), key);

    [Fact]
    public async Task ItKeepsItsPagesAndServesStaticFilesAsTheyAre()
    {
        Write("page/Page.aspx", "<%@ Page Language=\"C#\" %>marker: ORIGINAL");
        await using var host = await StartAsync();
        Assert.Equal("ORIGINAL", await GetAsync(host, "/page/Page.aspx", "marker"));

        // one the output cache has from before the change
        Write("cached.txt", "from before");
        Assert.Equal("from before", await host.Client.GetStringAsync("/cached.txt"));

        await RecycleAndHoldAsync();

        // the page goes with the code of the new version, which the old AppDomain doesn't have
        Replace("page/Page.aspx", "ORIGINAL", "EDITED");
        Write("cached.txt", "longer than it was before");
        Assert.Equal("longer than it was before", await host.Client.GetStringAsync("/cached.txt"));
        await StaticFileChanges.AreServedAsync(host.Client, "/", Site);
        Assert.Equal("ORIGINAL", await GetAsync(host, "/page/Page.aspx", "marker"));

        File.Delete(Data("wait"));
        await WaitForAsync(() => CountLogged(TookOver) == 1, "the new AppDomain taking over");
        Assert.Equal("EDITED", await GetAsync(host, "/page/Page.aspx", "marker"));
    }

    [Fact]
    public async Task ItSaysItIsShuttingDownOnlyOnceItDoes()
    {
        await using var host = await StartAsync();
        await RecycleAndHoldAsync();

        // an application may end its background work on this, and not start it again
        Assert.Equal("None", Lines.Get(await GetStateAsync(host), "shutdownReason"));

        File.Delete(Data("wait"));
        await WaitForAsync(() => LogCapture.EntriesFor(Log.AppId).Any(e => e.Contains(" unloading (host ") && e.Contains("BinDirChangeOrDirectoryRename")), "the old AppDomain unloading, for what it was to");
    }

    [Fact]
    public async Task ItKeepsThePagesThatChangeWhileAspNetWaitsForMoreChanges()
    {
        Write("page/Page.aspx", "<%@ Page Language=\"C#\" %>marker: ORIGINAL");
        SiteHost.WaitOutChanges(Site, 3);
        await using var host = await StartAsync();
        Assert.Equal("ORIGINAL", await GetAsync(host, "/page/Page.aspx", "marker"));

        // the rest of a deployment, which has begun with bin
        Write("App_Data/wait", "");
        Write("bin/changed.txt", "");
        await WaitForStateAsync(host, state => Lines.Get(state, "shutdownReason") != "None");
        Replace("page/Page.aspx", "ORIGINAL", "EDITED");

        await WaitForAsync(() => Started == 2, "another AppDomain starting", async () => Assert.Equal("ORIGINAL", await GetAsync(host, "/page/Page.aspx", "marker")));
        Assert.Equal("ORIGINAL", await GetAsync(host, "/page/Page.aspx", "marker"));
        File.Delete(Data("wait"));
        await WaitForAsync(() => CountLogged(TookOver) == 1, "the new AppDomain taking over");
        Assert.Equal("EDITED", await GetAsync(host, "/page/Page.aspx", "marker"));
    }

    [Fact]
    public async Task APageFirstAskedForByThenRunsOnItsOwnCode()
    {
        Write("App_Code/Product.cs", "public static class Product { public static string Number() { return \"1\"; } }");
        Write("version/Default.aspx", "<%@ Page Language=\"C#\" %>version: <%= Product.Number() %>\nassemblies: <%= string.Join(\" \", System.Linq.Enumerable.Select(System.Linq.Enumerable.Where(System.AppDomain.CurrentDomain.GetAssemblies(), a => a.FullName.StartsWith(\"App_Code.\")), a => a.GetName().Name)) %>\n");
        Write("hold/Hold.ashx", Hold);
        await using var host = await StartAsync(options =>
        {
            options.WarmUpUrls.Add("/version/");
            options.WarmUpUrls.Add("/hold/Hold.ashx");
        });

        // the new one compiles the page, in the folder both have for that, with the new App_Code
        Write("App_Data/hold", "");
        Write("App_Code/Product.cs", "public static class Product { public static string Number() { return \"2\"; } }");
        await WaitForAsync(() => Read("warmed").Any(w => w.Contains("Hold.ashx")), "the new AppDomain being asked for the last URL");

        var page = await host.Client.GetStringAsync("/version/");
        Assert.Equal("1", Lines.Get(page, "version"));
        Assert.DoesNotContain(" ", Lines.Get(page, "assemblies"));

        File.Delete(Data("hold"));
        await WaitForAsync(() => CountLogged(TookOver) == 1, "the new AppDomain taking over");
        Assert.Equal("2", await GetAsync(host, "/version/", "version"));
    }

    [Fact]
    public async Task ItsPagesGetTheControlsTheyWereCompiledFor()
    {
        Write("control/Part.ascx", "<%@ Control Language=\"C#\" ClassName=\"Part\" %>part");
        Write("control/Default.aspx", "<%@ Page Language=\"C#\" %><%@ Reference Control=\"~/control/Part.ascx\" %>part: <%= Request.QueryString[\"show\"] == null ? \"none\" : ((ASP.Part)LoadControl(\"~/control/Part.ascx\")).GetType().Name %>");

        // both compiled before the AppDomain starts, and nobody asks that one for the control before it is held
        await using (var earlier = await StartAsync())
            Assert.Equal("Part", await GetAsync(earlier, "/control/?show=1", "part"));

        await using var host = await StartAsync();
        Assert.Equal("none", await GetAsync(host, "/control/", "part"));
        await RecycleAndHoldAsync();
        Assert.Equal("Part", await GetAsync(host, "/control/?show=1", "part"));

        File.Delete(Data("wait"));
        await WaitForAsync(() => CountLogged(TookOver) == 1, "the new AppDomain taking over");
        Assert.Equal("Part", await GetAsync(host, "/control/?show=1", "part"));
    }

    [Fact]
    public async Task ItKeepsTheAssembliesOfBinNobodyHasNeededYet()
    {
        void Deploy(int version)
        {
            var assembly = Compiler.Compile(Data("build"), version.ToString(), "Parts", $"public static class Parts {{ public static string Version() {{ return \"{version}\"; }} }}");
            Directory.CreateDirectory(Path.Combine(Site, "bin"));
            File.Copy(assembly, Path.Combine(Site, "bin", "Parts.dll"), overwrite: true);
        }

        Deploy(1);
        Write("parts/Default.aspx", "<%@ Page Language=\"C#\" %>version: <%= Request.QueryString[\"show\"] == null ? \"none\" : System.Reflection.Assembly.Load(\"Parts\").GetType(\"Parts\").GetMethod(\"Version\").Invoke(null, null) %>");

        // ASP.NET loads all of bin to compile anything, so nothing is left to compile for the AppDomain to be held
        await using (var earlier = await StartAsync())
            Assert.Equal("none", await GetAsync(earlier, "/parts/", "version"));

        await using var host = await StartAsync();
        Assert.Equal("none", await GetAsync(host, "/parts/", "version"));
        Write("App_Data/wait", "");
        Deploy(2);
        await WaitForAsync(() => Started == 3, "another AppDomain starting");
        Assert.Equal("1", await GetAsync(host, "/parts/?show=1", "version"));

        File.Delete(Data("wait"));
        await WaitForAsync(() => CountLogged(TookOver) == 1, "the new AppDomain taking over");
        Assert.Equal("2", await GetAsync(host, "/parts/?show=1", "version"));
    }

    [Fact]
    public async Task WhatItCompilesForItselfGoesAtTheNextStart()
    {
        Write("late/Default.aspx", "<%@ Page Language=\"C#\" %>assembly: <%= GetType().Assembly.Location %>");
        string compiled;
        await using (var host = await StartAsync())
        {
            await RecycleAndHoldAsync();
            compiled = (await GetAsync(host, "/late/", "assembly"))!;
            File.Delete(Data("wait"));
            await WaitForAsync(() => Unloaded == 1, "the old AppDomain unloaded");
            Assert.True(File.Exists(compiled));
            Assert.NotEqual(compiled, await GetAsync(host, "/late/", "assembly"));
        }

        await using var next = await StartAsync();
        Assert.False(File.Exists(compiled));
    }

    [Theory]
    [InlineData("web.config")]
    [InlineData("bin/changed.txt")]
    [InlineData("App_Code/Cart.cs")]
    [InlineData("App_GlobalResources/Texts.de.resx")]
    public async Task TheNextReadsObjectsOfAppCodesTypes(string changed)
    {
        Write("App_Code/Cart.cs", "[System.Serializable] public class Cart { public int Items; }");
        Write("App_GlobalResources/Texts.resx", Resources("untranslated"));
        Write("App_GlobalResources/Texts.de.resx", Resources("alt"));

        // the first AppDomain writes it, as session state kept outside the process does, and view state
        Write("cart/Default.aspx", """
            <%@ Page Language="C#" %>
            <%@ Import Namespace="System.IO" %>
            <script runat="server">
                int Items()
                {
                    var file = Server.MapPath("~/App_Data/cart");
                    var formatter = new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter();
                    if (!File.Exists(file))
                        using (var stream = File.Create(file)) formatter.Serialize(stream, new Cart { Items = 3 });

                    using (var stream = File.OpenRead(file)) return ((Cart)formatter.Deserialize(stream)).Items;
                }
            </script>
            items: <%= Items() %>
            code: <%= typeof(Cart).Assembly.GetName().Name %>

            """);
        await using var host = await StartAsync();
        var page = await host.Client.GetStringAsync("/cart/");
        Assert.Equal("3", Lines.Get(page, "items"));
        var code = Lines.Get(page, "code");

        for (var i = 1; i < 3; i++)
        {
            switch (changed)
            {
                case "web.config":
                    Greet(i == 1 ? "hello from web.config" : "edited", i == 1 ? "edited" : "edited again");
                    break;
                case "App_Code/Cart.cs":
                    Write(changed, $"[System.Serializable] public class Cart {{ public int Items; public static int New{i}; }}");
                    break;
                case "bin/changed.txt":
                    Write(changed, new string('x', i));
                    break;
                default:
                    Write(changed, Resources("neu " + i));
                    break;
            }

            await WaitForAsync(() => CountLogged(TookOver) == i, "the new AppDomain taking over");
            page = await host.Client.GetStringAsync("/cart/");
            Assert.Equal("3", Lines.Get(page, "items"));

            // compiled anew only where it has to be
            if (changed == "web.config")
                Assert.Equal(code, Lines.Get(page, "code"));
            else
                Assert.NotEqual(code, Lines.Get(page, "code"));

            code = Lines.Get(page, "code");
        }
    }

    [Theory]
    [InlineData("global")]
    [InlineData("local")]
    public async Task TheNextHasTranslationsThatAloneChanged(string changed)
    {
        Replace("web.config", "<customErrors mode=\"Off\" />", "<customErrors mode=\"Off\" /><globalization uiCulture=\"de\" />");
        Write("App_GlobalResources/Texts.resx", Resources("untranslated"));
        Write("App_GlobalResources/Texts.de.resx", Resources("alt"));
        Write("texts/App_LocalResources/Default.aspx.resx", Resources("untranslated"));
        Write("texts/App_LocalResources/Default.aspx.de.resx", Resources("alt"));
        Write("texts/Default.aspx", "<%@ Page Language=\"C#\" %>global: <%= GetGlobalResourceObject(\"Texts\", \"Title\") %>\nlocal: <%= GetLocalResourceObject(\"Title\") %>\ntyped: <%= Resources.Texts.Title %>\n");
        await using var host = await StartAsync();

        // they are compiled into the file they were in before, if ASP.NET has its way
        for (var i = 0; i < 3; i++)
        {
            var now = i == 0 ? "alt" : "neu " + i;
            if (i > 0)
            {
                Write(changed == "global" ? "App_GlobalResources/Texts.de.resx" : "texts/App_LocalResources/Default.aspx.de.resx", Resources(now));
                await WaitForAsync(() => CountLogged(TookOver) == i, "the new AppDomain taking over");
            }

            var page = await host.Client.GetStringAsync("/texts/");
            Assert.Equal(changed == "global" ? now : "alt", Lines.Get(page, "global"));
            Assert.Equal(changed == "global" ? now : "alt", Lines.Get(page, "typed"));
            Assert.Equal(changed == "local" ? now : "alt", Lines.Get(page, "local"));
        }
    }

    [Fact]
    public async Task ItHasTheTranslationsNobodyHasAskedForYet()
    {
        Write("App_GlobalResources/Texts.resx", Resources("untranslated"));
        Write("App_GlobalResources/Texts.fr.resx", Resources("traduit"));
        Write("texts/Default.aspx", "<%@ Page Language=\"C#\" UICulture=\"auto\" %>title: <%= GetGlobalResourceObject(\"Texts\", \"Title\") %>");
        await using var host = await StartAsync();
        Assert.Equal("untranslated", await GetAsync(host, "/texts/", "title"));

        // the new AppDomain empties the folder of what isn't in use
        await RecycleAndHoldAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/texts/");
        request.Headers.Add("Accept-Language", "fr");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal("traduit", Lines.Get(await response.Content.ReadAsStringAsync(), "title"));

        // or the host would wait for it as long as it can
        File.Delete(Data("wait"));
    }

}
