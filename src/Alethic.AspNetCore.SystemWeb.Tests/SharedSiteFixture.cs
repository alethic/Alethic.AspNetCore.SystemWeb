using System;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// One served copy of the test site for the tests that only read it.
/// </summary>
public sealed class SharedSiteFixture : IAsyncLifetime
{

    SiteHost? host;

    public SiteHost Host => host ?? throw new InvalidOperationException("Not started.");

    public async ValueTask InitializeAsync()
    {
        host = await SiteHost.StartAsync();

        // ASP.NET compiles the site at its first requests, which takes many seconds while other tests do the same: more than
        // some tests give a request
        await host.Client.GetStringAsync("/Ping.ashx");
        await host.Client.GetStringAsync("/Echo.aspx");
    }

    public async ValueTask DisposeAsync()
    {
        if (host != null)
            await host.DisposeAsync();
    }

}
