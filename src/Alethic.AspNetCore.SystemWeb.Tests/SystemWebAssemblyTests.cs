using System;
using System.IO;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

using Xunit;

#if NET
using System.Runtime.Versioning;
#endif

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Putting the .NET Framework half and its symbols into an application's <c>bin</c>: a <c>bin</c> the host may not
/// write, and a copy there that another process has open.
/// </summary>
#if NET
[SupportedOSPlatform("windows")]
#endif
public sealed class SystemWebAssemblyTests
{

    /// <summary>
    /// The .NET Framework half beside this assembly, where the library finds it.
    /// </summary>
    static readonly string Assembly = Path.Combine(AppContext.BaseDirectory, "systemweb", SystemWebAssembly.AssemblyName);

    static readonly string SymbolsName = Path.ChangeExtension(SystemWebAssembly.AssemblyName, ".pdb");

    [Fact]
    public async Task UnwritableBinServesWithTheAssemblyAlreadyInIt()
    {
        var rule = DenyNewFiles();

        // a bin the host may read but not write, holding the assembly, as a read-only site must, but not its symbols
        await using var host = await SiteHost.StartAsync(configure: options =>
        {
            var folder = Path.Combine(options.PhysicalPath, "bin");
            Directory.CreateDirectory(folder);
            File.Copy(Assembly, Path.Combine(folder, SystemWebAssembly.AssemblyName));
            Change(folder, rule, add: true);
        });

        var bin = Path.Combine(host.SitePath, "bin");
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/Ping.ashx")).StatusCode);

            // the symbols only give the assembly's stack traces line numbers
            Assert.Contains(host.Log.Entries, entry => entry.StartsWith("Warning", StringComparison.Ordinal) && entry.Contains(SymbolsName));
            Assert.False(File.Exists(Path.Combine(bin, SymbolsName)));
        }
        finally
        {
            Change(bin, rule, add: false);
        }
    }

    [Fact]
    public async Task UnwritableBinWithoutTheAssemblyFailsAtStartup()
    {
        var rule = DenyNewFiles();

        // no AppDomain could load the library, so the host must not start
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SiteHost.StartAsync(configure: options =>
        {
            var folder = Path.Combine(options.PhysicalPath, "bin");
            Directory.CreateDirectory(folder);
            Change(folder, rule, add: true);
        }));
    }

    [Fact]
    public void ReplacingTheAssemblyWaitsOutAReaderInTheWay()
    {
        var site = Path.Combine(Path.GetTempPath(), "systemweb-tests", Guid.NewGuid().ToString("N"));
        var bin = Path.Combine(site, "bin");
        var target = Path.Combine(bin, SystemWebAssembly.AssemblyName);
        Directory.CreateDirectory(bin);
        File.WriteAllText(target, "an older build");
        try
        {
            // open as File.ReadAllBytes opens a file, sharing reading but not deletion, which replacing it needs: as a
            // host of an older version comparing it would, or a virus scanner
            var reader = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            var closer = new Thread(() =>
            {
                Thread.Sleep(200);
                reader.Dispose();
            });
            closer.Start();
            try
            {
                Assert.True(SystemWebAssembly.DeployTo(site, new LogCapture().CreateLogger("test")));
            }
            finally
            {
                closer.Join();
            }

            Assert.Equal(File.ReadAllBytes(Assembly), File.ReadAllBytes(target));
            Assert.Empty(Directory.GetFiles(bin, "*.tmp"));
        }
        finally
        {
            Directory.Delete(site, true);
        }
    }

    /// <summary>
    /// A rule that keeps this process's user from adding files to a folder, as a site's own account may be kept.
    /// </summary>
    static FileSystemAccessRule DenyNewFiles()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
    }

    /// <summary>
    /// Adds a rule to a folder, or removes it.
    /// </summary>
    static void Change(string folder, FileSystemAccessRule rule, bool add)
    {
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl();
        if (add)
            security.AddAccessRule(rule);
        else
            security.RemoveAccessRule(rule);

        info.SetAccessControl(security);
    }

}
