using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What serving a site leaves in its folder: nothing. Each ASP.NET AppDomain loads the library's assembly from the
/// <c>systemweb</c> folder beside the host, so the site's <c>bin</c> stays as it is.
/// </summary>
public sealed class SiteFolderTests
{

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServingLeavesTheSiteFolderAsItWas(bool bin)
    {
        var before = "";
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            // a bin of the site's own, which nothing may write to, or none, which nothing may create; before the start
            if (!bin)
                Directory.Delete(Path.Combine(options.PhysicalPath, "bin"), true);

            before = Snapshot(options.PhysicalPath);
        });

        // pages and a handler to compile, session state, a static file
        foreach (var path in new[] { "/Echo.aspx", "/Default.aspx", "/Session.aspx", "/Ping.ashx", "/static.html" })
            Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync(path)).StatusCode);

        // the AppDomain has unloaded once the host has stopped
        await host.StopAsync();

        Assert.Equal(before, Snapshot(host.SitePath));
        Assert.Equal(bin, Directory.Exists(Path.Combine(host.SitePath, "bin")));
    }

    /// <summary>
    /// Every folder under <paramref name="folder"/>, itself included, with its last write time, which a file added or
    /// removed changes; and every file, with its length, last write time and a hash of its contents.
    /// </summary>
    static string Snapshot(string folder)
    {
        using var sha = SHA256.Create();
        var lines = new List<string>() { $"\\ {Directory.GetLastWriteTimeUtc(folder).Ticks}" };
        foreach (var entry in Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).OrderBy(e => e, StringComparer.OrdinalIgnoreCase))
        {
            var relative = entry.Substring(folder.Length);
            if (Directory.Exists(entry))
                lines.Add($"{relative}\\ {Directory.GetLastWriteTimeUtc(entry).Ticks}");
            else
                lines.Add($"{relative} {new FileInfo(entry).Length} {File.GetLastWriteTimeUtc(entry).Ticks} {Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(entry)))}");
        }

        return string.Join("\n", lines);
    }

}
