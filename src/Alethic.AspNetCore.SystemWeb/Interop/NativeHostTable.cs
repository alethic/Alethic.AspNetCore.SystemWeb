using System;
using System.Runtime.InteropServices;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// Per ASP.NET AppDomain: entry points that land directly in that AppDomain.
/// </summary>
/// <remarks>
/// Compiled into both Alethic.AspNetCore.SystemWeb and Alethic.AspNetCore.SystemWeb.Shim, so the two sides of the native bridge share one layout. The host
/// allocates it in native memory.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
struct NativeHostTable
{

    /// <summary>
    /// Set by the host before <see cref="NativeBridgeTable.CreateHost"/>; passed back to
    /// <see cref="NativeBridgeTable.HostStopping"/>.
    /// </summary>
    public long Token;

    /// <summary>
    /// <c>int (byte* request, int length, long id)</c>: 1 accepted, 0 refused because the AppDomain is unloading, -1
    /// failed.
    /// </summary>
    public IntPtr ProcessRequest;

    /// <summary>
    /// As <see cref="ProcessRequest"/>, for a request of the host's own that asks whether the application works in this
    /// AppDomain: one that ends in an error of the application's, not in a 404 say, is logged, and answered with a status of
    /// 500 or above, whatever the application's <c>customErrors</c> or <c>Application_Error</c> made of it.
    /// </summary>
    public IntPtr WarmUp;

    /// <summary>
    /// <c>int ()</c>: whether ASP.NET has decided to unload the AppDomain. It may wait before it does, or asks the host
    /// (<see cref="NativeBridgeTable.HostLeaving"/>), for other changes to follow say: <c>httpRuntime</c>'s
    /// <c>waitChangeNotification</c>.
    /// </summary>
    public IntPtr IsGoing;

    /// <summary>
    /// <c>void ()</c>: another AppDomain for the application is about to be created, beside this one, which ASP.NET has
    /// decided to unload and which serves on.
    /// </summary>
    public IntPtr PrepareNext;

    /// <summary>
    /// <c>void ()</c>: the AppDomain takes over from such a one, once this returns.
    /// </summary>
    public IntPtr TakeOver;

    /// <summary>
    /// <c>void ()</c>: no more calls will come; ASP.NET may finish unloading the AppDomain.
    /// </summary>
    public IntPtr Release;

    /// <summary>
    /// How many requests may wait at once for a thread to run on in the AppDomain: as many as ASP.NET's own queue would let
    /// wait, <c>httpRuntime</c>'s <c>appRequestQueueLimit</c>.
    /// </summary>
    public int RequestQueueLimit;

    /// <summary>
    /// Set by the host before <see cref="NativeBridgeTable.CreateHost"/>: 1 if the application's requests run on .NET
    /// Framework's thread pool, as they do with <c>SystemWebThreads.ThreadPool</c> on a .NET Framework host, and 0 if not. A
    /// spare table keeps what an earlier attempt had, so the host sets it each time.
    /// </summary>
    public int RequestsOnFrameworkPool;

}
