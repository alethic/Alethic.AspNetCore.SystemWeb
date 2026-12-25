using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Logging;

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

    /// <summary>
    /// How long after ASP.NET began to unload an AppDomain the log says that it is still loaded, if it is, while no call
    /// into it runs.
    /// </summary>
    internal static TimeSpan StillLoadedAfter { get; set; } = TimeSpan.FromMinutes(1);

    // the loggers of the hosts that run, the latest last. The bridge outlives any one of them: what can't be told apart by
    // host, what the .NET Framework side logs about no AppDomain of an application, and a callback's lines for what it can't
    // find, goes to the latest. One that stops is forgotten, unless no other runs
    static readonly List<SystemWebLogs> hosts = new List<SystemWebLogs>();

    static NativeBridgeTable* table;
    static long nextToken;
    static volatile SystemWebLogs? logs;

    /// <summary>
    /// Starts the bridge, once per process: on .NET Framework by loading the .NET Framework half into this
    /// process's default AppDomain, on .NET 10 by first starting the .NET Framework runtime beside .NET 10. From now
    /// on, what it logs that can't be told apart by host goes to <paramref name="hostLogs"/>, until another host starts, or
    /// this one is forgotten.
    /// </summary>
    public static void EnsureStarted(SystemWebLogs hostLogs)
    {
        lock (hosts)
        {
            hosts.Remove(hostLogs);
            hosts.Add(hostLogs);
            logs = hostLogs;
        }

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
            // the server's own work is queued to .NET Framework's pool in the default AppDomain, as are the requests of
            // applications on the thread pool
            t->ServerOnFrameworkPool = 1;
            var entry = Assembly.LoadFrom(assemblyPath).GetType(EntryType, true)!.GetMethod(EntryMethod)!;
            var hr = (int)entry.Invoke(null, new object[] { argument })!;
#endif
            if (hr != 0)
                throw new InvalidOperationException($"Starting the System.Web bridge failed: 0x{hr:X8}.", Marshal.GetExceptionForHR(hr));

            table = t;
        }
    }

    /// <summary>
    /// The logs of the host that started last and still runs, for a line that can't be told apart by host; <c>null</c>
    /// before any has started.
    /// </summary>
    internal static SystemWebLogs? Logs => logs;

    /// <summary>
    /// Forgets a host that has stopped, whose loggers may be disposed of: what <see cref="EnsureStarted"/> said goes to
    /// it goes to the latest of those that still run, if any does.
    /// </summary>
    public static void Forget(SystemWebLogs hostLogs)
    {
        lock (hosts)
        {
            if (hosts.Remove(hostLogs) && hosts.Count > 0)
                logs = hosts[hosts.Count - 1];
        }
    }

    /// <summary>
    /// Starts an application under its app ID, in an ASP.NET AppDomain created for it, hosted as
    /// <paramref name="mode"/> says. One that ASP.NET could not initialize is there all the same, and
    /// <see cref="HostSlot.InitializationFailed"/> says so, and <see cref="HostSlot.HostingInitFailed"/> whether
    /// ASP.NET unloads its AppDomain after its first request. Returns <c>null</c>, keeping nothing, when there is no
    /// AppDomain to call: while the application's last AppDomain is still registered under the ID, when nothing is
    /// created; or if ASP.NET began to unload the new one as it was created, before its host could be put in it, when
    /// it is let go and <paramref name="abandoned"/> says so. <paramref name="creating"/> and
    /// <paramref name="leaving"/> become the slot's <see cref="HostSlot.Creating"/> and <see cref="HostSlot.Leaving"/>,
    /// which may both be called before this returns. The AppDomain's lines go to <paramref name="application"/>'s log,
    /// if given, and its data is the application's values. Throws <see cref="NotSupportedException"/> for an application
    /// in partial trust, and <see cref="InvalidOperationException"/> if creating the AppDomain fails otherwise.
    /// </summary>
    public static HostSlot? CreateHost(HostingMode mode, string physicalPath, string virtualPath, string appId, SystemWebApplication? application, Action? creating, Func<HostSlot, bool, bool>? leaving, out bool abandoned)
    {
        if (!spares.TryPop(out var slot))
            slot = new HostSlot(Interlocked.Increment(ref nextToken));

        slot.Application = application;
        slot.Creating = creating;
        slot.Leaving = leaving;
        slots[slot.Token] = slot;
#if NET
        slot.Table->RequestsOnFrameworkPool = 0;
#else
        slot.Table->RequestsOnFrameworkPool = application?.Threads == SystemWebThreads.ThreadPool ? 1 : 0;
#endif

        int hr;
        var values = application?.ApplicationValues;
        fixed (char* p = physicalPath)
        fixed (char* v = virtualPath)
        fixed (char* a = appId)
        fixed (byte* d = values)
            hr = ((delegate* unmanaged[Stdcall]<HostingMode, char*, char*, char*, NativeHostTable*, byte*, int, int>)table->CreateHost)(mode, p, v, a, slot.Table, d, values?.Length ?? 0);

        abandoned = hr == NativeBridgeTable.Abandoned;
        if (abandoned || hr == NativeBridgeTable.StillRegistered)
        {
            // nothing knows the slot's token, and nothing used its table but what is set above
            slots.TryRemove(slot.Token, out _);
            slot.Application = null;
            slot.Creating = null;
            slot.Leaving = null;
            spares.Push(slot);
            return null;
        }

        if (hr != NativeBridgeTable.Created && hr != NativeBridgeTable.NotInitialized && hr != NativeBridgeTable.HostingInitFailed)
        {
            slots.TryRemove(slot.Token, out _);
            if (hr == NativeBridgeTable.PartialTrust)
                throw new NotSupportedException($"The ASP.NET application for {virtualPath} at {physicalPath} is in partial trust, which isn't supported: its AppDomain refuses the library. Its trust level must be Full.");

            throw new InvalidOperationException($"Creating the ASP.NET AppDomain for {virtualPath} at {physicalPath} failed: 0x{hr:X8}. The log has the details.", Marshal.GetExceptionForHR(hr));
        }

        slot.InitializationFailed = hr != NativeBridgeTable.Created;
        slot.HostingInitFailed = hr == NativeBridgeTable.HostingInitFailed;
        return slot;
    }

    /// <summary>
    /// Starts unloading an ASP.NET AppDomain; <see cref="HostSlot.Unloaded"/> completes when it has gone.
    /// </summary>
    public static void StopHost(HostSlot slot) => ((delegate* unmanaged[Stdcall]<long, void>)table->StopHost)(slot.Token);

    /// <summary>
    /// How many calls into ASP.NET run now, in every AppDomain of every host's applications: requests', warm-ups' and the like.
    /// </summary>
    internal static int ActiveCalls
    {
        get
        {
            var calls = 0;
            foreach (var entry in slots)
                calls += entry.Value.Active;

            return calls;
        }
    }

    #region Callbacks

    // The bodies of the callbacks the .NET Framework side calls. Nothing may escape them into native code, their
    // logging included: the loggers throw nothing, and what a line names is looked up where a failure is caught.

    /// <summary>
    /// The request an ID names, or <c>null</c>, having logged it, if none can be found.
    /// </summary>
    static RequestState? FindRequest(long request, Exception failure, string callback)
    {
        try
        {
            return RequestState.FromId(request);
        }
        catch
        {
            logs?.Requests.UnknownRequest(failure, callback);
            return null;
        }
    }

    internal static int OnReadBody(long request, byte* buffer, int size, IntPtr ready)
    {
        try
        {
            return RequestState.FromId(request).Body!.Read(buffer, size, ready);
        }
        catch (Exception e)
        {
            if (FindRequest(request, e, "ReadBody") is { } state)
            {
                using (state.Log.BeginRequestScope(state.RequestId, state.Path))
                    state.Log.ReadForAspNetFailed(e, state.Path);
            }

            return -500;
        }
    }

    internal static int OnFlush(long request, NativeFlush* flush)
    {
        try
        {
            return RequestState.FromId(request).OnFlush(flush);
        }
        catch (Exception e)
        {
            if (FindRequest(request, e, "Flush") is { } state)
            {
                using (state.Log.BeginRequestScope(state.RequestId, state.Path))
                    state.Log.ReceiveFailed(e, state.Path);
            }

            return NativeBridgeTable.ClientGone;
        }
    }

    static int OnFinishFlush(long request)
    {
        try
        {
            return RequestState.FromId(request).FinishFlush();
        }
        catch
        {
            return NativeBridgeTable.ClientGone;
        }
    }

    static int OnIsClientConnected(long request)
    {
        try
        {
            return RequestState.FromId(request).OnIsClientConnected() ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    internal static int OnCloseConnection(long request)
    {
        try
        {
            RequestState.FromId(request).Close();
        }
        catch (Exception e)
        {
            if (FindRequest(request, e, "CloseConnection") is { } state)
            {
                using (state.Log.BeginRequestScope(state.RequestId, state.Path))
                    state.Log.CloseFailed(e, state.Path);
            }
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
        HostSlot? slot = null;
        try
        {
            return slots.TryGetValue(token, out slot) && slot.Leaving?.Invoke(slot, canServe != 0) == true ? 1 : 0;
        }
        catch (Exception e)
        {
            if (slot?.Application is { } application)
                application.Logs.Applications.LeavingFailed(e, application.VirtualPath, application.PhysicalPath, token);

            return 0;
        }
    }

    static int OnHostStopping(long token)
    {
        var active = 0;
        try
        {
            if (!slots.TryGetValue(token, out var slot))
                return 0;

            active = slot.Retire(out var first);
            if (slot.Application is { } application)
            {
                application.Logs.Applications.Retired(application.VirtualPath, application.PhysicalPath, token, active);
                if (first)
                    WatchUnloading(slot, application);
            }
        }
        catch
        {
            // the count stands whatever follows it: a 0 for calls still running would let ASP.NET unload under them
        }

        return active;
    }

    /// <summary>
    /// Says in the log, once <see cref="StillLoadedAfter"/> has passed, if the AppDomain that ASP.NET has begun to unload is
    /// still there, though no call into it runs: ASP.NET waits for requests of its own, which the host can't see. While calls
    /// run, the .NET Framework side says so, once ASP.NET's <c>shutdownTimeout</c> has run out.
    /// </summary>
    static void WatchUnloading(HostSlot slot, SystemWebApplication application) => Task.Delay(StillLoadedAfter).ContinueWith(_ =>
    {
        if (!slot.Unloaded.IsCompleted && slot.Active == 0 && slot.SinceRetired is { } since)
            application.Logs.Applications.StillLoaded(application.VirtualPath, application.PhysicalPath, slot.Token, Math.Round(since.TotalSeconds));
    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    static void OnHostUnloaded(long token)
    {
        try
        {
            if (!slots.TryRemove(token, out var slot))
                return;

            slot.OnUnloaded();
            if (slot.Application is { } application)
                application.Logs.Applications.Unloaded(application.VirtualPath, application.PhysicalPath, token, Math.Round(slot.SinceRetired?.TotalSeconds ?? 0, 1));
        }
        catch
        {

        }
    }

    static void OnLog(int level, int eventId, long token, char* message, int length, char* exception, int exceptionLength)
    {
        try
        {
            LogFromFramework(level, eventId, token, new string(message, 0, length), exception == null || exceptionLength <= 0 ? null : new string(exception, 0, exceptionLength));
        }
        catch
        {

        }
    }

    /// <summary>
    /// Logs a line of the .NET Framework side's, as <see cref="NativeBridgeTable.Log"/> says: in the log of the host of the
    /// application whose AppDomain the token is of, whichever host started last; else, for a line about none, or about one
    /// of an application that the host has no more, in the latest host's. Throws nothing.
    /// </summary>
    internal static void LogFromFramework(int level, int eventId, long token, string message, string? exception)
    {
        try
        {
            var application = token != 0 && slots.TryGetValue(token, out var slot) ? slot.Application : null;
            var target = application?.Logs ?? logs;
            target?.Framework.Log((LogLevel)level, new EventId(eventId), new FrameworkMessage(message, token, application), exception == null ? null : new FrameworkException(exception), FrameworkMessage.Format);
        }
        catch
        {

        }
    }

    static int OnCallsInside(long token)
    {
        try
        {
            if (token == 0)
                return ActiveCalls;

            return slots.TryGetValue(token, out var slot) ? slot.Active : 0;
        }
        catch
        {
            return -1;
        }
    }

    static int OnMinPoolThreads()
    {
#if NET
        // whose applications run on .NET 10's pool, which ThreadPoolMinimum sets itself
        return 0;
#else
        try
        {
            return ThreadPoolMinimum.Most;
        }
        catch
        {
            return -1;
        }
#endif
    }

#if NET

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int ReadBody(long request, byte* buffer, int size, IntPtr ready) => OnReadBody(request, buffer, size, ready);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Flush(long request, NativeFlush* flush) => OnFlush(request, flush);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int FinishFlush(long request) => OnFinishFlush(request);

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
    static void Log(int level, int eventId, long token, char* message, int length, char* exception, int exceptionLength) => OnLog(level, eventId, token, message, length, exception, exceptionLength);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int CallsInside(long token) => OnCallsInside(token);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int MinPoolThreads() => OnMinPoolThreads();

    static void SetCallbacks(NativeBridgeTable* t)
    {
        t->ReadBody = (IntPtr)(delegate* unmanaged[Stdcall]<long, byte*, int, IntPtr, int>)&ReadBody;
        t->Flush = (IntPtr)(delegate* unmanaged[Stdcall]<long, NativeFlush*, int>)&Flush;
        t->FinishFlush = (IntPtr)(delegate* unmanaged[Stdcall]<long, int>)&FinishFlush;
        t->IsClientConnected = (IntPtr)(delegate* unmanaged[Stdcall]<long, int>)&IsClientConnected;
        t->CloseConnection = (IntPtr)(delegate* unmanaged[Stdcall]<long, int>)&CloseConnection;
        t->HostCreating = (IntPtr)(delegate* unmanaged[Stdcall]<long, void>)&HostCreating;
        t->HostLeaving = (IntPtr)(delegate* unmanaged[Stdcall]<long, int, int>)&HostLeaving;
        t->HostStopping = (IntPtr)(delegate* unmanaged[Stdcall]<long, int>)&HostStopping;
        t->HostUnloaded = (IntPtr)(delegate* unmanaged[Stdcall]<long, void>)&HostUnloaded;
        t->Log = (IntPtr)(delegate* unmanaged[Stdcall]<int, int, long, char*, int, char*, int, void>)&Log;
        t->CallsInside = (IntPtr)(delegate* unmanaged[Stdcall]<long, int>)&CallsInside;
        t->MinPoolThreads = (IntPtr)(delegate* unmanaged[Stdcall]<int>)&MinPoolThreads;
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
    delegate void LogCallback(int level, int eventId, long token, char* message, int length, char* exception, int exceptionLength);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int CountCallback();

    // the delegates behind the published pointers live as long as the process
    static readonly ReadBodyCallback readBody = OnReadBody;
    static readonly FlushCallback flush = OnFlush;
    static readonly LongCallback finishFlush = OnFinishFlush;
    static readonly LongCallback isClientConnected = OnIsClientConnected;
    static readonly LongCallback closeConnection = OnCloseConnection;
    static readonly TokenCallback hostCreating = OnHostCreating;
    static readonly HostLeavingCallback hostLeaving = OnHostLeaving;
    static readonly LongCallback hostStopping = OnHostStopping;
    static readonly TokenCallback hostUnloaded = OnHostUnloaded;
    static readonly LogCallback log = OnLog;
    static readonly LongCallback callsInside = OnCallsInside;
    static readonly CountCallback minPoolThreads = OnMinPoolThreads;

    static void SetCallbacks(NativeBridgeTable* t)
    {
        t->ReadBody = Marshal.GetFunctionPointerForDelegate(readBody);
        t->Flush = Marshal.GetFunctionPointerForDelegate(flush);
        t->FinishFlush = Marshal.GetFunctionPointerForDelegate(finishFlush);
        t->IsClientConnected = Marshal.GetFunctionPointerForDelegate(isClientConnected);
        t->CloseConnection = Marshal.GetFunctionPointerForDelegate(closeConnection);
        t->HostCreating = Marshal.GetFunctionPointerForDelegate(hostCreating);
        t->HostLeaving = Marshal.GetFunctionPointerForDelegate(hostLeaving);
        t->HostStopping = Marshal.GetFunctionPointerForDelegate(hostStopping);
        t->HostUnloaded = Marshal.GetFunctionPointerForDelegate(hostUnloaded);
        t->Log = Marshal.GetFunctionPointerForDelegate(log);
        t->CallsInside = Marshal.GetFunctionPointerForDelegate(callsInside);
        t->MinPoolThreads = Marshal.GetFunctionPointerForDelegate(minPoolThreads);
    }

#endif

    #endregion

}
