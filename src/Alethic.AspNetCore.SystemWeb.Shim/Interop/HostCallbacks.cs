using System;

using Alethic.AspNetCore.SystemWeb.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Interop;

/// <summary>
/// The host's callbacks, called through their function pointers, and <see cref="ThreadWaits"/>, which is the default
/// AppDomain's. Statics are per AppDomain, so the default AppDomain and each ASP.NET AppDomain read their own copy out of
/// the same table.
/// </summary>
/// <remarks>
/// Not through <c>Marshal.GetDelegateForFunctionPointer</c>: when the host is itself .NET Framework, the pointers
/// were made by <c>Marshal.GetFunctionPointerForDelegate</c> in the same runtime, and .NET Framework then hands back
/// the host's original delegate, of the host's delegate type, instead of making one of the type asked for. Before
/// <see cref="Initialize"/> has run in an AppDomain, the callbacks do nothing and return 0 or false, and
/// <see cref="Log"/> writes to standard error, rather than call address 0, which would end the process. Each call is made in
/// a <c>finally</c>, which nothing interrupts: ASP.NET aborts the thread of a request that has run out of time, and in a
/// .NET Framework host that would end the host's own code halfway, as it runs on the same runtime.
/// </remarks>
static unsafe class HostCallbacks
{

    public const int Debug = NativeBridgeTable.LogDebug;
    public const int Information = NativeBridgeTable.LogInformation;
    public const int Warning = NativeBridgeTable.LogWarning;
    public const int Error = NativeBridgeTable.LogError;

    static IntPtr readBody;
    static IntPtr flush;
    static IntPtr finishFlush;
    static IntPtr isClientConnected;
    static IntPtr closeConnection;
    static IntPtr hostCreating;
    static IntPtr hostLeaving;
    static IntPtr hostStopping;
    static IntPtr hostUnloaded;
    static IntPtr log;
    static IntPtr callsInside;
    static IntPtr minPoolThreads;
    static IntPtr threadWaits;

    /// <summary>
    /// The host token of this AppDomain, for the lines about it that code with no token of its own logs: an ASP.NET
    /// AppDomain's, once its <see cref="NativeHost"/> is attached; 0 in the default AppDomain, whose lines are about the
    /// process unless they name a host themselves.
    /// </summary>
    public static long Token { get; private set; }

    /// <summary>
    /// Reads the callbacks out of the bridge table, for this AppDomain, and its host token, if it is an ASP.NET AppDomain.
    /// </summary>
    public static void Initialize(NativeBridgeTable* bridge, long token = 0)
    {
        Token = token;
        readBody = bridge->ReadBody;
        flush = bridge->Flush;
        finishFlush = bridge->FinishFlush;
        isClientConnected = bridge->IsClientConnected;
        closeConnection = bridge->CloseConnection;
        hostCreating = bridge->HostCreating;
        hostLeaving = bridge->HostLeaving;
        hostStopping = bridge->HostStopping;
        hostUnloaded = bridge->HostUnloaded;
        log = bridge->Log;
        callsInside = bridge->CallsInside;
        minPoolThreads = bridge->MinPoolThreads;
        threadWaits = bridge->ThreadWaits;
    }

    public static int ReadBody(long request, byte* buffer, int size, IntPtr ready)
    {
        var f = readBody;
        var result = 0;
        try
        {

        }
        finally
        {
            if (f != IntPtr.Zero)
                result = ((delegate* unmanaged[Stdcall]<long, byte*, int, IntPtr, int>)f)(request, buffer, size, ready);
        }

        return result;
    }

    public static int Flush(long request, NativeFlush* part)
    {
        var f = flush;
        var result = 0;
        try
        {

        }
        finally
        {
            if (f != IntPtr.Zero)
                result = ((delegate* unmanaged[Stdcall]<long, NativeFlush*, int>)f)(request, part);
        }

        return result;
    }

    public static int FinishFlush(long request) => Call(finishFlush, request);

    public static bool IsClientConnected(long request) => Call(isClientConnected, request) != 0;

    public static void CloseConnection(long request) => Call(closeConnection, request);

    public static void HostCreating(long token) => Tell(hostCreating, token);

    public static bool HostLeaving(long token, bool canServe)
    {
        var f = hostLeaving;
        var result = 0;
        try
        {

        }
        finally
        {
            if (f != IntPtr.Zero)
                result = ((delegate* unmanaged[Stdcall]<long, int, int>)f)(token, canServe ? 1 : 0);
        }

        return result != 0;
    }

    public static int HostStopping(long token) => Call(hostStopping, token);

    public static void HostUnloaded(long token) => Tell(hostUnloaded, token);

    /// <summary>
    /// How many calls into ASP.NET run now, as the host counts them: into the AppDomain created with the table of host token
    /// <paramref name="token"/>, or for 0 into every AppDomain, whichever application's; -1 if it can't tell, or before the
    /// bridge is up.
    /// </summary>
    public static int CallsInside(long token = 0) => Count(callsInside, token);

    /// <summary>
    /// How many worker threads the pool is to start without delay, at least, once an application's requests run on it, as the
    /// host has it now: the most that its applications ask for with <c>MinPoolThreads</c>, and 0 on a .NET 10 host; -1 if it
    /// can't tell, or before the bridge is up.
    /// </summary>
    public static int MinPoolThreads() => Count(minPoolThreads);

    /// <summary>
    /// Asks the host for a count, through <paramref name="f"/>, an <c>int ()</c>; -1 if there is none.
    /// </summary>
    static int Count(IntPtr f)
    {
        var result = -1;
        try
        {

        }
        finally
        {
            if (f != IntPtr.Zero)
                result = ((delegate* unmanaged[Stdcall]<int>)f)();
        }

        return result;
    }

    /// <summary>
    /// Asks the host for a count of what <paramref name="value"/> names, through <paramref name="f"/>, an <c>int (long)</c>;
    /// -1 if there is none.
    /// </summary>
    static int Count(IntPtr f, long value)
    {
        var result = -1;
        try
        {

        }
        finally
        {
            if (f != IntPtr.Zero)
                result = ((delegate* unmanaged[Stdcall]<long, int>)f)(value);
        }

        return result;
    }

    public static void ThreadWaits(int change)
    {
        var f = threadWaits;
        try
        {

        }
        finally
        {
            if (f != IntPtr.Zero)
                ((delegate* unmanaged[Stdcall]<int, void>)f)(change);
        }
    }

    /// <summary>
    /// Calls the callback at <paramref name="f"/>, an <c>int (long)</c>.
    /// </summary>
    static int Call(IntPtr f, long value)
    {
        var result = 0;
        try
        {

        }
        finally
        {
            if (f != IntPtr.Zero)
                result = ((delegate* unmanaged[Stdcall]<long, int>)f)(value);
        }

        return result;
    }

    /// <summary>
    /// Calls the callback at <paramref name="f"/>, a <c>void (long)</c>.
    /// </summary>
    static void Tell(IntPtr f, long value)
    {
        try
        {

        }
        finally
        {
            if (f != IntPtr.Zero)
                ((delegate* unmanaged[Stdcall]<long, void>)f)(value);
        }
    }

    /// <summary>
    /// Logs through the host's logger, with <paramref name="exception"/> as the line's exception, if there is one; to standard
    /// error before the bridge is up. See <see cref="NativeBridgeTable.Log"/>.
    /// </summary>
    /// <param name="level">One of <see cref="Debug"/> to <see cref="Error"/>.</param>
    /// <param name="eventId">The line's event ID, one of <see cref="LogEvents"/>.</param>
    /// <param name="token">The host token of the AppDomain the line is about, whose host's log it goes to; 0 for none.</param>
    /// <param name="message">The line.</param>
    /// <param name="exception">What the line reports, or <c>null</c>.</param>
    public static void Log(int level, int eventId, long token, string message, Exception? exception = null)
    {
        var text = exception?.ToString();
        if (log == IntPtr.Zero)
        {
            Console.Error.WriteLine(text == null ? message : message + Environment.NewLine + text);
            return;
        }

        try
        {

        }
        finally
        {
            fixed (char* p = message)
            fixed (char* e = text)
                ((delegate* unmanaged[Stdcall]<int, int, long, char*, int, char*, int, void>)log)(level, eventId, token, p, message.Length, e, text?.Length ?? 0);
        }
    }

    /// <summary>
    /// <see cref="Log"/>, throwing nothing: for a catch in an entry point or a callback, which nothing may escape into native
    /// code. Callers pass a literal and references, which allocate nothing, so what is built is built inside the guard, out of
    /// memory included.
    /// </summary>
    public static void TryLog(int level, int eventId, long token, string message, Exception? exception = null)
    {
        try
        {
            Log(level, eventId, token, message, exception);
        }
        catch
        {

        }
    }

}
