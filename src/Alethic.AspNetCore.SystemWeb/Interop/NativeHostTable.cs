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
    /// <c>void ()</c>: no more calls will come; ASP.NET may finish unloading the AppDomain.
    /// </summary>
    public IntPtr Release;

}
