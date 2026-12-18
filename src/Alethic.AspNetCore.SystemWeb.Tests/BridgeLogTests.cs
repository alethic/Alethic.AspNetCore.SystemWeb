using System;

using Alethic.AspNetCore.SystemWeb.Interop;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What the bridge logs for no host in particular, which goes to the host started last. Not beside other tests, whose hosts
/// would get it.
/// </summary>
[Collection(typeof(SerialCollection))]
public sealed class BridgeLogTests
{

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

}
