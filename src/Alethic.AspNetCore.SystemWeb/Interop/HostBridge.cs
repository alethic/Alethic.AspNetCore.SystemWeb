using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;

using Microsoft.Extensions.Logging;

#if NET
using System.Runtime.CompilerServices;
#else
using System.Reflection;
#endif

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// The host's half of the native bridge, one per process: the .NET Framework runtime, and the bridge into it, can
/// be started only once. Owns the bridge table and the callbacks the .NET Framework side calls.
/// </summary>
static unsafe class HostBridge
{

    const string EntryType = "Alethic.AspNetCore.SystemWeb.Shim.NativeEntry";
    const string EntryMethod = "Bootstrap";

    static readonly object startLock = new object();
    static readonly ConcurrentDictionary<long, HostSlot> slots = new ConcurrentDictionary<long, HostSlot>();

    // the slots of attempts that created nothing, which later attempts, of any application, take first: each holds native
    // memory that is never freed. Never more than the most attempts ever under way at once, as only the attempt that
    // holds a slot puts it back
    static readonly ConcurrentStack<HostSlot> spares = new ConcurrentStack<HostSlot>();

    static NativeBridgeTable* table;
    static long nextToken;
    static volatile ILogger? logger;
    static volatile ILogger? frameworkLogger;

    /// <summary>
    /// Starts the bridge, once per process: on .NET Framework by loading the .NET Framework half into this
    /// process's default AppDomain, on .NET 10 by first starting the .NET Framework runtime beside .NET 10.
    /// </summary>
    public static void EnsureStarted(ILoggerFactory loggerFactory)
    {
        // the latest host's loggers; the bridge outlives any one of them
        logger = loggerFactory.CreateLogger("Alethic.AspNetCore.SystemWeb");
        frameworkLogger = loggerFactory.CreateLogger("Alethic.AspNetCore.SystemWeb.Shim");

        if (table != null)
            return;

        lock (startLock)
        {
            if (table != null)
                return;

            // first, so a start that fails to find it allocates no table; the next host tries again
            var assemblyPath = SystemWebAssembly.Path;

            // never freed: from Bootstrap on, the .NET Framework side may hold it, even if Bootstrap then fails
            var t = (NativeBridgeTable*)Marshal.AllocHGlobal(sizeof(NativeBridgeTable));
            *t = default;
            SetCallbacks(t);

            var argument = ((long)t).ToString("x", CultureInfo.InvariantCulture);
#if NET
            FrameworkRuntime.Start();
            var hr = FrameworkRuntime.ExecuteInDefaultAppDomain(assemblyPath, EntryType, EntryMethod, argument);
#else
            var entry = Assembly.LoadFrom(assemblyPath).GetType(EntryType, true)!.GetMethod(EntryMethod)!;
            var hr = (int)entry.Invoke(null, new object[] { argument })!;
#endif
            if (hr != 0)
                throw new InvalidOperationException($"Starting the System.Web bridge failed: 0x{hr:X8}.", Marshal.GetExceptionForHR(hr));

            table = t;
        }
    }

    /// <summary>
    /// Starts an application under its app ID, in an ASP.NET AppDomain created for it, or, once per process, in the host's
    /// own, as <paramref name="mode"/> says. One that ASP.NET could not initialize is there all the same, and
    /// <see cref="HostSlot.InitializationFailed"/> says so, and <see cref="HostSlot.HostingInitFailed"/> whether ASP.NET
    /// unloads its AppDomain after its first request. Returns <c>null</c>, keeping nothing, when there is no AppDomain to
    /// call, which an integrated application always has: while the application's last AppDomain is still registered under
    /// the ID, when nothing is created; or if ASP.NET began to unload the new one as it was created, before its host could
    /// be put in it, when it is let go and <paramref name="abandoned"/> says so. <paramref name="creating"/> and
    /// <paramref name="leaving"/> become the slot's <see cref="HostSlot.Creating"/> and <see cref="HostSlot.Leaving"/>, which
    /// may both be called before this returns.
    /// </summary>
    public static HostSlot? CreateHost(HostingMode mode, string physicalPath, string virtualPath, string appId, Action? creating, Func<HostSlot, bool, bool>? leaving, out bool abandoned)
    {
        if (!spares.TryPop(out var slot))
            slot = new HostSlot(System.Threading.Interlocked.Increment(ref nextToken));

        slot.Creating = creating;
        slot.Leaving = leaving;
        slots[slot.Token] = slot;

        int hr;
        fixed (char* p = physicalPath)
        fixed (char* v = virtualPath)
        fixed (char* a = appId)
            hr = ((delegate* unmanaged[Stdcall]<HostingMode, char*, char*, char*, NativeHostTable*, int>)table->CreateHost)(mode, p, v, a, slot.Table);

        abandoned = hr == NativeBridgeTable.Abandoned;
        if (abandoned || hr == NativeBridgeTable.StillRegistered)
        {
            // nothing knows the slot's token, and nothing used its table
            slots.TryRemove(slot.Token, out _);
            slot.Creating = null;
            slot.Leaving = null;
            spares.Push(slot);
            return null;
        }

        if (hr != NativeBridgeTable.Created && hr != NativeBridgeTable.NotInitialized && hr != NativeBridgeTable.HostingInitFailed)
        {
            slots.TryRemove(slot.Token, out _);
            var what = mode == HostingMode.Integrated ? "Starting the ASP.NET application" : "Creating the ASP.NET AppDomain";
            throw new InvalidOperationException($"{what} for {virtualPath} at {physicalPath} failed: 0x{hr:X8}. The log has the details.", Marshal.GetExceptionForHR(hr));
        }

        slot.InitializationFailed = hr != NativeBridgeTable.Created;
        slot.HostingInitFailed = hr == NativeBridgeTable.HostingInitFailed;
        return slot;
    }

    /// <summary>
    /// Starts unloading an ASP.NET AppDomain; <see cref="HostSlot.Unloaded"/> completes when it has gone.
    /// </summary>
    public static void StopHost(HostSlot slot) => ((delegate* unmanaged[Stdcall]<long, void>)table->StopHost)(slot.Token);

    #region Callbacks

    // The bodies of the callbacks the .NET Framework side calls. Nothing may escape them into native code, their
    // logging included.

    /// <summary>
    /// Logs from a callback, throwing nothing: Microsoft.Extensions.Logging rethrows what a provider throws, as an
    /// <see cref="AggregateException"/>.
    /// </summary>
    static void TryLog(LogLevel level, Exception? exception, string message, params object?[] args)
    {
        try
        {
            logger?.Log(level, exception, message, args);
        }
        catch
        {

        }
    }

    static int OnReadBody(long request, byte* buffer, int size, IntPtr ready)
    {
        try
        {
            return RequestState.FromId(request).Body!.Read(buffer, size, ready);
        }
        catch (Exception e)
        {
            TryLog(LogLevel.Error, e, "Reading a request's body for ASP.NET failed.");
            return -500;
        }
    }

    static int OnFlush(long request, NativeFlush* flush)
    {
        try
        {
            return RequestState.FromId(request).OnFlush(flush);
        }
        catch (Exception e)
        {
            TryLog(LogLevel.Error, e, "Receiving a response from ASP.NET failed.");
            return NativeBridgeTable.ClientGone;
        }
    }

    static int OnIsClientConnected(long request)
    {
        try
        {
            return RequestState.FromId(request).IsClientConnected ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    static int OnCloseConnection(long request)
    {
        try
        {
            RequestState.FromId(request).Close();
        }
        catch (Exception e)
        {
            TryLog(LogLevel.Error, e, "Closing the connection for ASP.NET failed.");
        }

        return 0;
    }

    static void OnHostCreating(long token)
    {
        try
        {
            if (slots.TryGetValue(token, out var slot))
                slot.Creating?.Invoke();
        }
        catch
        {

        }
    }

    static int OnHostLeaving(long token, int canServe)
    {
        try
        {
            return slots.TryGetValue(token, out var slot) && slot.Leaving?.Invoke(slot, canServe != 0) == true ? 1 : 0;
        }
        catch (Exception e)
        {
            TryLog(LogLevel.Error, e, "Having an ASP.NET AppDomain serve until another has taken over failed, so it unloads.");
            return 0;
        }
    }

    static int OnHostStopping(long token)
    {
        var active = 0;
        try
        {
            if (slots.TryGetValue(token, out var slot))
            {
                active = slot.Retire();
                TryLog(LogLevel.Debug, null, "ASP.NET AppDomain for host {Token} retired with {Active} call(s) into it still running.", token, active);
            }
        }
        catch
        {
            // the count stands whatever the logging does, the boxing of its arguments included: a 0 for calls still
            // running would let ASP.NET unload under them
        }

        return active;
    }

    static void OnHostUnloaded(long token)
    {
        try
        {
            if (slots.TryRemove(token, out var slot))
            {
                slot.OnUnloaded();
                TryLog(LogLevel.Debug, null, "ASP.NET AppDomain for host {Token} unloaded.", token);
            }
        }
        catch
        {

        }
    }

    static void OnLog(int level, char* message, int length)
    {
        try
        {
            frameworkLogger?.Log((LogLevel)level, "{Message}", new string(message, 0, length));
        }
        catch
        {

        }
    }

#if NET

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int ReadBody(long request, byte* buffer, int size, IntPtr ready) => OnReadBody(request, buffer, size, ready);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Flush(long request, NativeFlush* flush) => OnFlush(request, flush);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int IsClientConnected(long request) => OnIsClientConnected(request);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int CloseConnection(long request) => OnCloseConnection(request);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void HostCreating(long token) => OnHostCreating(token);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int HostLeaving(long token, int canServe) => OnHostLeaving(token, canServe);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int HostStopping(long token) => OnHostStopping(token);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void HostUnloaded(long token) => OnHostUnloaded(token);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void Log(int level, char* message, int length) => OnLog(level, message, length);

    static void SetCallbacks(NativeBridgeTable* t)
    {
        t->ReadBody = (IntPtr)(delegate* unmanaged[Stdcall]<long, byte*, int, IntPtr, int>)&ReadBody;
        t->Flush = (IntPtr)(delegate* unmanaged[Stdcall]<long, NativeFlush*, int>)&Flush;
        t->IsClientConnected = (IntPtr)(delegate* unmanaged[Stdcall]<long, int>)&IsClientConnected;
        t->CloseConnection = (IntPtr)(delegate* unmanaged[Stdcall]<long, int>)&CloseConnection;
        t->HostCreating = (IntPtr)(delegate* unmanaged[Stdcall]<long, void>)&HostCreating;
        t->HostLeaving = (IntPtr)(delegate* unmanaged[Stdcall]<long, int, int>)&HostLeaving;
        t->HostStopping = (IntPtr)(delegate* unmanaged[Stdcall]<long, int>)&HostStopping;
        t->HostUnloaded = (IntPtr)(delegate* unmanaged[Stdcall]<long, void>)&HostUnloaded;
        t->Log = (IntPtr)(delegate* unmanaged[Stdcall]<int, char*, int, void>)&Log;
    }

#else

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int ReadBodyCallback(long request, byte* buffer, int size, IntPtr ready);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int FlushCallback(long request, NativeFlush* flush);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int LongCallback(long value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int HostLeavingCallback(long token, int canServe);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void TokenCallback(long token);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void LogCallback(int level, char* message, int length);

    // the delegates behind the published pointers live as long as the process
    static readonly ReadBodyCallback readBody = OnReadBody;
    static readonly FlushCallback flush = OnFlush;
    static readonly LongCallback isClientConnected = OnIsClientConnected;
    static readonly LongCallback closeConnection = OnCloseConnection;
    static readonly TokenCallback hostCreating = OnHostCreating;
    static readonly HostLeavingCallback hostLeaving = OnHostLeaving;
    static readonly LongCallback hostStopping = OnHostStopping;
    static readonly TokenCallback hostUnloaded = OnHostUnloaded;
    static readonly LogCallback log = OnLog;

    static void SetCallbacks(NativeBridgeTable* t)
    {
        t->ReadBody = Marshal.GetFunctionPointerForDelegate(readBody);
        t->Flush = Marshal.GetFunctionPointerForDelegate(flush);
        t->IsClientConnected = Marshal.GetFunctionPointerForDelegate(isClientConnected);
        t->CloseConnection = Marshal.GetFunctionPointerForDelegate(closeConnection);
        t->HostCreating = Marshal.GetFunctionPointerForDelegate(hostCreating);
        t->HostLeaving = Marshal.GetFunctionPointerForDelegate(hostLeaving);
        t->HostStopping = Marshal.GetFunctionPointerForDelegate(hostStopping);
        t->HostUnloaded = Marshal.GetFunctionPointerForDelegate(hostUnloaded);
        t->Log = Marshal.GetFunctionPointerForDelegate(log);
    }

#endif

    #endregion

}
