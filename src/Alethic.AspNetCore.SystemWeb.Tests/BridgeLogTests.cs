using System;
using System.Linq;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.Extensions.Logging;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What the bridge logs for no host in particular, which goes to the host started last, and where the .NET Framework side's
/// lines go. Not beside other tests, whose hosts would get them.
/// </summary>
[Collection(typeof(SerialCollection))]
public sealed class BridgeLogTests
{

    const string FrameworkCategory = "Alethic.AspNetCore.SystemWeb.Shim";

    [Fact]
    public void CallbackForARequestTheHostCannotFindIsAnError()
    {
        var log = new LogCapture();
        var logs = log.CreateLogs();
        HostBridge.EnsureStarted(logs);
        try
        {
            // as for a request whose state was freed while ASP.NET still had it
            Assert.Equal(0, HostBridge.OnCloseConnection(0));
        }
        finally
        {
            HostBridge.Forget(logs);
        }

        Assert.Contains(log.Entries, entry => entry.StartsWith("Error Alethic.AspNetCore.SystemWeb.Requests: ASP.NET's CloseConnection callback failed for a request the host could not find. ", StringComparison.Ordinal));
    }

    /// <summary>
    /// The bridge's levels are those of the host's log, which takes them as they are.
    /// </summary>
    [Fact]
    public void LevelsAreTheLogsLevels()
    {
        Assert.Equal((int)LogLevel.Debug, NativeBridgeTable.LogDebug);
        Assert.Equal((int)LogLevel.Information, NativeBridgeTable.LogInformation);
        Assert.Equal((int)LogLevel.Warning, NativeBridgeTable.LogWarning);
        Assert.Equal((int)LogLevel.Error, NativeBridgeTable.LogError);
    }

    /// <summary>
    /// A line about no AppDomain goes to the host started last, at its level, with its event ID, and with the text of the
    /// exception it reports as an exception whose <see cref="Exception.ToString"/> is that text.
    /// </summary>
    [Fact]
    public void LineAboutNoAppDomainGoesToTheLatestHost()
    {
        const string Text = "System.InvalidOperationException: Thrown by the test.\r\n   at Somewhere.Something()";
        var log = new LogCapture();
        var logs = log.CreateLogs();
        HostBridge.EnsureStarted(logs);
        try
        {
            HostBridge.LogFromFramework(NativeBridgeTable.LogWarning, 499, 0, "A line about no AppDomain.", Text);
        }
        finally
        {
            HostBridge.Forget(logs);
        }

        var line = Assert.Single(log.Records, r => r.Message == "A line about no AppDomain.");
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal(FrameworkCategory, line.Category);
        Assert.Equal(499, line.EventId.Id);
        var exception = Assert.IsType<FrameworkException>(line.Exception);
        Assert.Equal("System.InvalidOperationException: Thrown by the test.", exception.Message);
        Assert.Equal(Text, exception.ToString());
        Assert.DoesNotContain(line.Values, v => v.Key is "AppId" or "Token");
        Assert.Contains(line.Values, v => v.Key == "Message" && (string?)v.Value == "A line about no AppDomain.");
    }

    /// <summary>
    /// A line about an AppDomain goes to the log of its application's host, with the application's values, though another
    /// host started later.
    /// </summary>
    [Fact]
    public async Task LineAboutAnAppDomainGoesToItsApplicationsHost()
    {
        await using var first = await SiteHost.StartAsync();
        await first.Client.GetStringAsync("/Ping.ashx");
        await using var second = await SiteHost.StartAsync();
        await second.Client.GetStringAsync("/Ping.ashx");

        // the first's AppDomain unloads as its host stops, which is not the latest
        await first.StopAsync();

        var appId = first.Log.AppId;
        var unloading = Assert.Single(first.Log.Records, r => r.Category == FrameworkCategory && r.EventId.Id == 432);
        Assert.Contains(unloading.Values, v => v.Key == "AppId" && (string?)v.Value == appId);
        Assert.Contains(unloading.Values, v => v.Key == "VirtualPath" && (string?)v.Value == "/");
        Assert.Contains(unloading.Values, v => v.Key == "Token" && v.Value is long token && unloading.Message.Contains($"(host {token})"));
        Assert.DoesNotContain(second.Log.Entries, e => e.Contains(appId + "-"));
    }

}
