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

    public async ValueTask InitializeAsync() => host = await SiteHost.StartAsync();

    public async ValueTask DisposeAsync()
    {
        if (host != null)
            await host.DisposeAsync();
    }

}
