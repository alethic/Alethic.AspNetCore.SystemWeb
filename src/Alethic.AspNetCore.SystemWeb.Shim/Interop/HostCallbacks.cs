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

    public const int Debug = 1;
    public const int Information = 2;
    public const int Warning = 3;
    public const int Error = 4;

    static IntPtr readBody;
    static IntPtr flush;
    static IntPtr isClientConnected;
    static IntPtr closeConnection;
    static IntPtr hostCreating;
    static IntPtr hostLeaving;
    static IntPtr hostStopping;
    static IntPtr hostUnloaded;
    static IntPtr log;
    static IntPtr threadWaits;

    /// <summary>
    /// Reads the callbacks out of the bridge table, for this AppDomain.
    /// </summary>
    public static void Initialize(NativeBridgeTable* bridge)
    {
        readBody = bridge->ReadBody;
        flush = bridge->Flush;
        isClientConnected = bridge->IsClientConnected;
        closeConnection = bridge->CloseConnection;
        hostCreating = bridge->HostCreating;
        hostLeaving = bridge->HostLeaving;
        hostStopping = bridge->HostStopping;
        hostUnloaded = bridge->HostUnloaded;
        log = bridge->Log;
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
    /// Logs through the host's logger; to standard error before the bridge is up.
    /// </summary>
    public static void Log(int level, string message)
    {
        if (log == IntPtr.Zero)
        {
            Console.Error.WriteLine(message);
            return;
        }

        try
        {

        }
        finally
        {
            fixed (char* p = message)
                ((delegate* unmanaged[Stdcall]<int, char*, int, void>)log)(level, p, message.Length);
        }
    }

    /// <summary>
    /// Logs <paramref name="text"/>, followed by <paramref name="exception"/> if there is one, throwing nothing: for a
    /// catch in an entry point or a callback, which nothing may escape into native code. The message is built inside
    /// the guard, out of memory included, so callers pass a literal and a reference, which allocate nothing.
    /// </summary>
    public static void TryLog(int level, string text, Exception? exception = null)
    {
        try
        {
            Log(level, exception == null ? text : text + exception);
        }
        catch
        {

        }
    }

}
