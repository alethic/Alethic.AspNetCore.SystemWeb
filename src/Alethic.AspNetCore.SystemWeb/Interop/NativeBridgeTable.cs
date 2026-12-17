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
    /// <see cref="CreateHost"/>: the AppDomain is created, and its table filled in.
    /// </summary>
    public const int Created = 0;

    /// <summary>
    /// <see cref="CreateHost"/>: the AppDomain is created, and its table filled in, but ASP.NET could not initialize the
    /// application, which it reports to the AppDomain's requests until it unloads the AppDomain itself.
    /// </summary>
    public const int NotInitialized = 1;

    /// <summary>
    /// <see cref="CreateHost"/>: nothing was created, as an AppDomain is still registered under the app ID.
    /// </summary>
    public const int StillRegistered = 2;

    /// <summary>
    /// <see cref="CreateHost"/>: an AppDomain was created, but ASP.NET began to unload it as it was created, before its
    /// <c>NativeHost</c> could be put in it; it was let go.
    /// </summary>
    public const int Abandoned = 3;

    /// <summary>
    /// <see cref="CreateHost"/>: as <see cref="NotInitialized"/>, but ASP.NET failed early, as it initialized the
    /// AppDomain's hosting, on the application's configuration mostly: <c>web.config</c> does not parse, say. ASP.NET
    /// unloads such an AppDomain as soon as it has answered a request with the error, and the next fails the same way
    /// until the application is fixed.
    /// </summary>
    public const int HostingInitFailed = 4;

    /// <summary>
    /// Host: <c>void (long request, int status, char* reason, int reasonLength, char* headers, int headersLength, byte* body, int bodyLength, int endOfRequest)</c>.
    /// Headers are names and values, alternating, sent with the first flush only; each is its length in chars as two
    /// chars, high half first, then its chars, so a value can hold any character. A negative status, with
    /// <c>endOfRequest</c>, says ASP.NET's response could not be handed over: the host aborts what has gone out of it.
    /// Once a call has carried <c>endOfRequest</c>, the host may free the request's ID; nothing may use it after.
    /// </summary>
    public IntPtr Flush;

    /// <summary>
    /// Host: <c>int (long request)</c>.
    /// </summary>
    public IntPtr IsClientConnected;

    /// <summary>
    /// Host: <c>int (long request)</c>. ASP.NET's <c>Response.Close()</c>, which takes effect after the flushes before it.
    /// </summary>
    public IntPtr CloseConnection;

    /// <summary>
    /// Host: <c>int (long hostToken)</c>. An ASP.NET AppDomain is starting to unload; returns the number of calls into
    /// it still running, a <see cref="NativeHostTable.Release"/> still on its way counting as one.
    /// </summary>
    public IntPtr HostStopping;

    /// <summary>
    /// Host: <c>void (long hostToken)</c>. An ASP.NET AppDomain is unloading now, or the application in the default
    /// AppDomain has ended; nothing will call back from it again.
    /// </summary>
    public IntPtr HostUnloaded;

    /// <summary>
    /// Host: <c>void (int level, char* message, int length)</c>. The level is a Microsoft.Extensions.Logging
    /// <c>LogLevel</c>.
    /// </summary>
    public IntPtr Log;

    /// <summary>
    /// .NET Framework: <c>int (char* physicalPath, char* virtualPath, char* appId, NativeHostTable* host)</c>. Creates an
    /// ASP.NET AppDomain under the application's app ID, which every AppDomain of the application shares, and fills in
    /// its table. Returns <see cref="Created"/>, <see cref="NotInitialized"/> or <see cref="HostingInitFailed"/>, for an
    /// AppDomain the host can call; <see cref="StillRegistered"/> or <see cref="Abandoned"/>, for none, in which case
    /// nothing used the table but its token, and the same table may be passed again; or a failing HRESULT, with whatever
    /// the attempt created already unloading.
    /// </summary>
    public IntPtr CreateHost;

    /// <summary>
    /// .NET Framework: <c>void (long hostToken)</c>. Starts unloading the ASP.NET AppDomain created with that token's
    /// table, whatever else its app ID names by now; <see cref="HostUnloaded"/> follows once its requests have finished.
    /// </summary>
    public IntPtr StopHost;

    /// <summary>
    /// .NET Framework: <c>int (char* physicalPath, char* virtualPath, char* appId, NativeHostTable* host)</c>. Starts an
    /// application in the default AppDomain itself, which is a .NET Framework host's own, once per process, and fills in
    /// its table. For .NET Framework hosts only. Returns
    /// <see cref="Created"/>, <see cref="NotInitialized"/> or <see cref="HostingInitFailed"/>, as
    /// <see cref="CreateHost"/> does, or a failing HRESULT. <see cref="StopHost"/> ends the application, and
    /// <see cref="HostUnloaded"/> follows once it has ended, though the AppDomain stays.
    /// </summary>
    public IntPtr StartIntegrated;

}
