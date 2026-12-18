#if NET

using System;

using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// Has Kestrel take as much over an HTTP/2 connection, before anyone has read it, as all of the connection's requests may
/// send. A body is read only as ASP.NET asks for it, and nobody does for a request that waits for another's lock on their
/// session. By default two such bodies fill the connection, and the request that has the lock never gets the rest of its own.
/// </summary>
sealed class Http2ConnectionWindow : IPostConfigureOptions<KestrelServerOptions>
{

    /// <summary>
    /// Runs after all the host does to the options, and leaves the window as it is if the host has set a size other than
    /// Kestrel's default.
    /// </summary>
    public void PostConfigure(string? name, KestrelServerOptions options)
    {
        var limits = options.Limits.Http2;
        if (limits.InitialConnectionWindowSize != new Http2Limits().InitialConnectionWindowSize)
            return;

        // twice as much, as Kestrel gives back what has been read only once that is half of it
        var size = 2L * limits.MaxStreamsPerConnection * limits.InitialStreamWindowSize;
        limits.InitialConnectionWindowSize = (int)Math.Min(int.MaxValue, Math.Max(limits.InitialConnectionWindowSize, size));
    }

}

#endif
