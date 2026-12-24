using System;
using System.Runtime.InteropServices;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// Process-wide: callbacks into the host, and entry points into the .NET Framework default AppDomain.
/// </summary>
/// <remarks>
/// Compiled into both Alethic.AspNetCore.SystemWeb and Alethic.AspNetCore.SystemWeb.Shim, so the two sides of the native bridge share one layout. The host
/// allocates it in native memory. Every call across the bridge, in either direction, is a plain unmanaged function
/// pointer taking blittable arguments. No call into the host waits for the client: on .NET Framework, ASP.NET's side waits
/// itself, on an event, where ASP.NET can abort the thread of a request that has run out of time.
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
    /// <see cref="CreateHost"/>: an AppDomain was created, but ASP.NET has the application in partial trust, and the
    /// AppDomain refuses the library; it has started to unload.
    /// </summary>
    public const int PartialTrust = 5;

    /// <summary>
    /// <see cref="Flush"/>: ASP.NET may go on.
    /// </summary>
    public const int GoOn = 0;

    /// <summary>
    /// <see cref="Flush"/>: the client has gone, or the connection is closed, so nothing more will reach it.
    /// </summary>
    public const int ClientGone = -1;

    /// <summary>
    /// <see cref="ReadBody"/> and <see cref="Flush"/>: not now. The host has reset the event it was given, and sets it once
    /// there is more to read, or room again.
    /// </summary>
    public const int Wait = int.MinValue;

    /// <summary>
    /// <see cref="Log"/>'s levels, which are Microsoft.Extensions.Logging's <c>LogLevel</c>'s: Debug.
    /// </summary>
    public const int LogDebug = 1;

    /// <summary>
    /// <see cref="Log"/>: Information.
    /// </summary>
    public const int LogInformation = 2;

    /// <summary>
    /// <see cref="Log"/>: Warning.
    /// </summary>
    public const int LogWarning = 3;

    /// <summary>
    /// <see cref="Log"/>: Error.
    /// </summary>
    public const int LogError = 4;

    /// <summary>
    /// Host: <c>int (long request, byte* buffer, int size, HANDLE ready)</c>. Reads on in the request's body, past the part
    /// that came with the request. Returns how many bytes it read, 0 at the end; <see cref="Wait"/> if there are none yet,
    /// <c>ready</c> being the manual-reset event to wait for, of which the host keeps a duplicate; or, if the rest can't be
    /// read, an HTTP status that says why, negated: 400, the client sent something malformed or has gone; 408, it sends too
    /// slowly; 413, it sends more than the server takes; 500, the host failed.
    /// </summary>
    public IntPtr ReadBody;

    /// <summary>
    /// Host: <c>int (long request, NativeFlush* flush)</c>. Takes the next part of the response, to write it to the client in
    /// its own time. Returns <see cref="GoOn"/>; <see cref="ClientGone"/>, if the client had gone before the first part of the
    /// same flush came, or that flush has failed since, as <see cref="FinishFlush"/> has it; or <see cref="Wait"/>, if so much
    /// waits to be written that ASP.NET should too, which it answers only if given <see cref="NativeFlush.Room"/>. It has the
    /// part all the same.
    /// </summary>
    public IntPtr Flush;

    /// <summary>
    /// Host: <c>int (long request)</c>. What became of a flush that was answered with <see cref="Wait"/>, once the host has set
    /// its event. Returns <see cref="ClientGone"/> if writing the response has failed, ASP.NET has closed the connection, or the
    /// client has gone before it could have the whole response; otherwise <see cref="GoOn"/>. That is not whether
    /// <see cref="IsClientConnected"/>: a client may well leave once it has all of it, and the flush that brought it the last
    /// has not failed for that.
    /// </summary>
    public IntPtr FinishFlush;

    /// <summary>
    /// Host: <c>int (long request)</c>.
    /// </summary>
    public IntPtr IsClientConnected;

    /// <summary>
    /// Host: <c>int (long request)</c>. ASP.NET's <c>Response.Close()</c>, which takes effect after the flushes before it.
    /// </summary>
    public IntPtr CloseConnection;

    /// <summary>
    /// Host: <c>void (long hostToken)</c>. ASP.NET begins to create the AppDomain <see cref="CreateHost"/> was asked for, which
    /// had to wait until then for others under way, whichever application's: they are created one at a time.
    /// </summary>
    public IntPtr HostCreating;

    /// <summary>
    /// Host: <c>int (long hostToken, int canServe)</c>. ASP.NET has decided to unload an AppDomain created with
    /// <see cref="HostingMode.ExternalOverlapped"/>, whose app ID is free for another by now; it still serves. Returns 1 if
    /// it is to serve on, until the host calls <see cref="StopHost"/> for it; 0 if it is to unload now, as one with nothing
    /// to serve does whatever is returned, for which <c>canServe</c> is 0.
    /// </summary>
    public IntPtr HostLeaving;

    /// <summary>
    /// Host: <c>int (long hostToken)</c>. An ASP.NET AppDomain is starting to unload; returns the number of calls into
    /// it still running, a <see cref="NativeHostTable.Release"/> still on its way counting as one.
    /// </summary>
    public IntPtr HostStopping;

    /// <summary>
    /// Host: <c>void (long hostToken)</c>. An ASP.NET AppDomain is unloading now; nothing will call back from it again.
    /// </summary>
    public IntPtr HostUnloaded;

    /// <summary>
    /// Host: <c>void (int level, int eventId, long hostToken, char* message, int length, char* exception, int
    /// exceptionLength)</c>. Logs a line of the .NET Framework side's: at one of the levels <see cref="LogDebug"/> to
    /// <see cref="LogError"/>, with its own event ID, in the log of the host whose application the token's AppDomain
    /// serves, or for 0, a line about no AppDomain in particular, in the log of the host that last started an application.
    /// The exception, if any, is the text of what the line reports, its <c>ToString()</c>; null for none.
    /// </summary>
    public IntPtr Log;

    /// <summary>
    /// Host: <c>int (long hostToken)</c>. How many calls into ASP.NET run now, as the host counts them, requests', warm-ups'
    /// and the like: into the AppDomain created with that token's table, 0 once it has unloaded; or for 0, into every
    /// AppDomain of every application of the process. -1 if it can't tell.
    /// </summary>
    public IntPtr CallsInside;

    /// <summary>
    /// Host: <c>int ()</c>. How many worker threads .NET Framework's thread pool is to start without delay, at least, once an
    /// application's requests run on it: the most that the process's applications ask for with
    /// <c>SystemWebApplicationOptions.MinPoolThreads</c>, as the host has it now; 0 on a .NET 10 host, whose applications run
    /// on .NET 10's pool; -1 if it can't tell. The .NET Framework side asks each time ASP.NET has come up in an AppDomain,
    /// under the lock that guards the pool's limits, so that it gives the pool no older a value than another host of the
    /// process has since asked for.
    /// </summary>
    public IntPtr MinPoolThreads;

    /// <summary>
    /// .NET Framework: <c>void (int change)</c>. One more of its thread pool's threads waits for a client, 1, or one less, -1.
    /// Called by whichever AppDomain's ASP.NET has it wait, not by the host: the process has only the one pool, whose limits
    /// the default AppDomain keeps.
    /// </summary>
    public IntPtr ThreadWaits;

    /// <summary>
    /// .NET Framework: <c>int (int mode, char* physicalPath, char* virtualPath, char* appId, NativeHostTable* host, byte*
    /// values, int valuesLength)</c>, the mode being a <see cref="HostingMode"/>, and the values the application's, a block in
    /// the layout <see cref="NativeValueKind"/> describes, good for the length of the call; <c>null</c> and 0 for none.
    /// Starts an application under its app ID, in an ASP.NET AppDomain it creates, every one of which the application has
    /// shares the ID, publishes the values as the AppDomain's data, and fills in its table. Returns <see cref="Created"/>,
    /// <see cref="NotInitialized"/> or <see cref="HostingInitFailed"/>, for an AppDomain the host can call;
    /// <see cref="StillRegistered"/> or <see cref="Abandoned"/> for none, in which case nothing used the table but its
    /// token and, for <see cref="Abandoned"/>, its <see cref="NativeHostTable.RequestsOnFrameworkPool"/>, which the host
    /// sets before each call: the same table may be passed again. Or, with whatever the attempt created already
    /// unloading, <see cref="PartialTrust"/>, or a failing HRESULT.
    /// </summary>
    public IntPtr CreateHost;

    /// <summary>
    /// .NET Framework: <c>void (long hostToken)</c>. Starts unloading the ASP.NET AppDomain created with that token's
    /// table, whatever else its app ID names by now; <see cref="HostUnloaded"/> follows once its requests have finished.
    /// </summary>
    public IntPtr StopHost;

    /// <summary>
    /// Set by the host before <c>Bootstrap</c>: 1 on a .NET Framework host, whose server's own work, and with
    /// <c>SystemWebThreads.ThreadPool</c> its applications' requests, are queued to .NET Framework's thread pool in the default
    /// AppDomain; 0 on a .NET 10 host.
    /// </summary>
    public int ServerOnFrameworkPool;

}
