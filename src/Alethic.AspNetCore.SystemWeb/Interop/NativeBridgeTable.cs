using System;
using System.Runtime.InteropServices;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// Process-wide: callbacks into the host, and entry points into the .NET Framework default AppDomain.
/// </summary>
/// <remarks>
/// Compiled into both Alethic.AspNetCore.SystemWeb and Alethic.AspNetCore.SystemWeb.Shim, so the two sides of the native bridge share one layout. The host
/// allocates it in native memory. Every call across the bridge, in either direction, is a plain unmanaged function
/// pointer taking blittable arguments.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
struct NativeBridgeTable
{

    /// <summary>
    /// Host: <c>void (long request, int status, char* reason, int reasonLength, char* headers, int headersLength, byte* body, int bodyLength, int endOfRequest)</c>.
    /// Headers are <c>name\0value\0</c> pairs, sent with the first flush only.
    /// </summary>
    public IntPtr Flush;

    /// <summary>
    /// Host: <c>int (long request)</c>.
    /// </summary>
    public IntPtr IsClientConnected;

    /// <summary>
    /// Host: <c>int (long request)</c>.
    /// </summary>
    public IntPtr CloseConnection;

    /// <summary>
    /// Host: <c>int (long hostToken)</c>. An ASP.NET AppDomain is starting to unload; returns the number of calls into
    /// it still running.
    /// </summary>
    public IntPtr HostStopping;

    /// <summary>
    /// Host: <c>void (long hostToken)</c>. An ASP.NET AppDomain is unloading now; nothing will call back from it again.
    /// </summary>
    public IntPtr HostUnloaded;

    /// <summary>
    /// Host: <c>void (int level, char* message, int length)</c>. The level is a Microsoft.Extensions.Logging
    /// <c>LogLevel</c>.
    /// </summary>
    public IntPtr Log;

    /// <summary>
    /// .NET Framework: <c>int (char* physicalPath, char* virtualPath, NativeHostTable* host)</c>. Creates an ASP.NET
    /// AppDomain and fills in its table; returns an HRESULT.
    /// </summary>
    public IntPtr CreateHost;

    /// <summary>
    /// .NET Framework: <c>void (long hostToken)</c>. Starts unloading an ASP.NET AppDomain; <see cref="HostUnloaded"/>
    /// follows once its requests have finished.
    /// </summary>
    public IntPtr StopHost;

}
