using System;
using System.Threading.Tasks;

using Xunit;

namespace Huygens.Tests
{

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

    /// <summary>
    /// Reads the <c>key: value</c> lines the test site's text pages write.
    /// </summary>
    static class Lines
    {

        public static string? Get(string text, string key)
        {
            foreach (var line in text.Split('\n'))
                if (line.StartsWith(key + ": ", StringComparison.Ordinal))
                    return line.Substring(key.Length + 2).TrimEnd('\r');

            return null;
        }

    }

}
