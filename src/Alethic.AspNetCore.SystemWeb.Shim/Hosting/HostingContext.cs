using System;

using Alethic.AspNetCore.SystemWeb.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// What the steps of one pipeline share: the application the host asked for, and the <see cref="NativeHost"/> they put in
/// its AppDomain.
/// </summary>
sealed unsafe class HostingContext
{

    public HostingContext(IntPtr bridge, IntPtr hostTable, string appId, string virtualPath, string physicalPath)
    {
        Bridge = bridge;
        HostTable = hostTable;
        AppId = appId;
        VirtualPath = virtualPath;
        PhysicalPath = physicalPath;
    }

    /// <summary>
    /// The address of the bridge table.
    /// </summary>
    public IntPtr Bridge { get; }

    /// <summary>
    /// The address of the host table to fill in.
    /// </summary>
    public IntPtr HostTable { get; }

    /// <summary>
    /// The host's token for what is being hosted, which it gets back in the callbacks.
    /// </summary>
    public long Token => ((NativeHostTable*)HostTable)->Token;

    /// <summary>
    /// Whether the application's requests run on .NET Framework's thread pool: see
    /// <see cref="NativeHostTable.RequestsOnFrameworkPool"/>.
    /// </summary>
    public bool RequestsOnFrameworkPool => ((NativeHostTable*)HostTable)->RequestsOnFrameworkPool != 0;

    public string AppId { get; }

    public string VirtualPath { get; }

    public string PhysicalPath { get; }

    /// <summary>
    /// The application's end of the bridge, once a step has put it in the application's AppDomain; <c>null</c> again if
    /// that AppDomain was let go, as one is that a later step failed in.
    /// </summary>
    public NativeHost? Host { get; set; }

}
