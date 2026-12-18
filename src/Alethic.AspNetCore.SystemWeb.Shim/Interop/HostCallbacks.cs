using System;

using Alethic.AspNetCore.SystemWeb.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Interop;

/// <summary>
/// The host's callbacks, called through their function pointers. Statics are per AppDomain, so the default
/// AppDomain and each ASP.NET AppDomain read their own copy out of the same table.
/// </summary>
/// <remarks>
/// Not through <c>Marshal.GetDelegateForFunctionPointer</c>: when the host is itself .NET Framework, the pointers
/// were made by <c>Marshal.GetFunctionPointerForDelegate</c> in the same runtime, and .NET Framework then hands back
/// the host's original delegate, of the host's delegate type, instead of making one of the type asked for. Before
/// <see cref="Initialize"/> has run in an AppDomain, the callbacks do nothing and return 0 or false, and
/// <see cref="Log"/> writes to standard error, rather than call address 0, which would end the process.
/// </remarks>
static unsafe class HostCallbacks
{

    public const int Debug = 1;
    public const int Information = 2;
    public const int Warning = 3;
    public const int Error = 4;

    static IntPtr flush;
    static IntPtr isClientConnected;
    static IntPtr closeConnection;
    static IntPtr hostCreating;
    static IntPtr hostLeaving;
    static IntPtr hostStopping;
    static IntPtr hostUnloaded;
    static IntPtr log;

    /// <summary>
    /// Reads the callbacks out of the bridge table, for this AppDomain.
    /// </summary>
    public static void Initialize(NativeBridgeTable* bridge)
    {
        flush = bridge->Flush;
        isClientConnected = bridge->IsClientConnected;
        closeConnection = bridge->CloseConnection;
        hostCreating = bridge->HostCreating;
        hostLeaving = bridge->HostLeaving;
        hostStopping = bridge->HostStopping;
        hostUnloaded = bridge->HostUnloaded;
        log = bridge->Log;
    }

    public static void Flush(long request, int statusCode, char* reason, int reasonLength, char* headers, int headersLength, byte* body, int bodyLength, bool endOfRequest)
    {
        var f = flush;
        if (f != IntPtr.Zero)
            ((delegate* unmanaged[Stdcall]<long, int, char*, int, char*, int, byte*, int, int, void>)f)(request, statusCode, reason, reasonLength, headers, headersLength, body, bodyLength, endOfRequest ? 1 : 0);
    }

    public static bool IsClientConnected(long request)
    {
        var f = isClientConnected;
        return f != IntPtr.Zero && ((delegate* unmanaged[Stdcall]<long, int>)f)(request) != 0;
    }

    public static void CloseConnection(long request)
    {
        var f = closeConnection;
        if (f != IntPtr.Zero)
            ((delegate* unmanaged[Stdcall]<long, int>)f)(request);
    }

    public static void HostCreating(long token)
    {
        var f = hostCreating;
        if (f != IntPtr.Zero)
            ((delegate* unmanaged[Stdcall]<long, void>)f)(token);
    }

    public static bool HostLeaving(long token, bool canServe)
    {
        var f = hostLeaving;
        return f != IntPtr.Zero && ((delegate* unmanaged[Stdcall]<long, int, int>)f)(token, canServe ? 1 : 0) != 0;
    }

    public static int HostStopping(long token)
    {
        var f = hostStopping;
        return f != IntPtr.Zero ? ((delegate* unmanaged[Stdcall]<long, int>)f)(token) : 0;
    }

    public static void HostUnloaded(long token)
    {
        var f = hostUnloaded;
        if (f != IntPtr.Zero)
            ((delegate* unmanaged[Stdcall]<long, void>)f)(token);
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

        fixed (char* p = message)
            ((delegate* unmanaged[Stdcall]<int, char*, int, void>)log)(level, p, message.Length);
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
