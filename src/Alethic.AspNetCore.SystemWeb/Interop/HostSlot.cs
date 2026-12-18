using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// One ASP.NET AppDomain's entry points, and a count of the calls into it under way.
/// </summary>
/// <remarks>
/// Calling an entry point after its AppDomain unloads would bring the process down. So once ASP.NET says the
/// AppDomain is going (<see cref="Retire"/>) no new call starts, and the AppDomain is let go only when the last
/// running call returns.
/// </remarks>
sealed unsafe class HostSlot
{

    const int RetiredFlag = 1 << 30;

    readonly TaskCompletionSource<bool> retired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<bool> unloaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    static readonly Task<bool> Taken = Task.FromResult(true);
    static readonly Task<bool> Refused = Task.FromResult(false);

    SemaphoreSlim threads = new SemaphoreSlim(int.MaxValue);
    int waiting;
    int state;
    int released;

    // the Stopwatch timestamp of when ASP.NET first said the AppDomain is going, or 0
    long retiredAt;

    public HostSlot(long token)
    {
        Token = token;

        // freed never: a call may still be on its way through it while the AppDomain goes, and it is small
        Table = (NativeHostTable*)Marshal.AllocHGlobal(sizeof(NativeHostTable));
        *Table = default;
        Table->Token = token;
    }

    public long Token { get; }

    public NativeHostTable* Table { get; }

    /// <summary>
    /// The application the AppDomain serves, whose log has its lines.
    /// </summary>
    public SystemWebApplication? Application { get; set; }

    /// <summary>
    /// How the application is hosted in the AppDomain.
    /// </summary>
    public HostingMode Mode { get; set; }

    public bool IsRetired => (Volatile.Read(ref state) & RetiredFlag) != 0;

    /// <summary>
    /// How many calls into the AppDomain are under way.
    /// </summary>
    public int Active => Volatile.Read(ref state) & ~RetiredFlag;

    /// <summary>
    /// How long ago ASP.NET said the AppDomain is going, or <c>null</c> if it has not.
    /// </summary>
    public TimeSpan? SinceRetired
    {
        get
        {
            var at = Volatile.Read(ref retiredAt);
            return at == 0 ? null : TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - at) / (double)Stopwatch.Frequency);
        }
    }

    /// <summary>
    /// Whether ASP.NET could not initialize the application in this AppDomain. It answers the AppDomain's requests
    /// with the error, and unloads the AppDomain itself.
    /// </summary>
    public bool InitializationFailed { get; set; }

    /// <summary>
    /// Whether ASP.NET failed as early as it initialized the AppDomain's hosting, on the application's configuration
    /// mostly, a <c>web.config</c> that does not parse say. <see cref="InitializationFailed"/> is set too. ASP.NET then
    /// unloads the AppDomain as soon as it has answered a request with the error, and the next fails the same way.
    /// </summary>
    public bool HostingInitFailed { get; set; }

    /// <summary>
    /// Called as ASP.NET begins to create the AppDomain, which it may first have to wait for: see
    /// <see cref="NativeBridgeTable.HostCreating"/>.
    /// </summary>
    public Action? Creating { get; set; }

    /// <summary>
    /// Asked, on a thread of ASP.NET's, once ASP.NET has decided to unload the AppDomain, if it was created with
    /// <see cref="HostingMode.ExternalOverlapped"/>: whether it is to serve on, until <see cref="HostBridge.StopHost"/>,
    /// and told whether it could. It unloads if there is nobody to ask.
    /// </summary>
    public Func<HostSlot, bool, bool>? Leaving { get; set; }

    /// <summary>
    /// Whether ASP.NET has decided to unload the AppDomain, as far as <see cref="Leaving"/> was asked. The application that
    /// has the slot sets it, under the lock on its state.
    /// </summary>
    public bool IsLeaving { get; set; }

    /// <summary>
    /// Completes when ASP.NET has said the AppDomain is going.
    /// </summary>
    public Task Retired => retired.Task;

    /// <summary>
    /// Completes when the AppDomain has unloaded; for an integrated application, whose AppDomain stays, when the
    /// application has ended.
    /// </summary>
    public Task Unloaded => unloaded.Task;

    /// <summary>
    /// Starts a call, unless the AppDomain is going.
    /// </summary>
    public bool TryEnter()
    {
        while (true)
        {
            var s = Volatile.Read(ref state);
            if ((s & RetiredFlag) != 0)
                return false;

            if (Interlocked.CompareExchange(ref state, s + 1, s) == s)
                return true;
        }
    }

    /// <summary>
    /// Ends a call. The last one out of a retired AppDomain lets it go.
    /// </summary>
    public void Exit()
    {
        if (Interlocked.Decrement(ref state) == RetiredFlag && Interlocked.Exchange(ref released, 1) == 0)
            ((delegate* unmanaged[Stdcall]<void>)Table->Release)();
    }

    /// <summary>
    /// ASP.NET says the AppDomain is going, for the first time if <paramref name="first"/>. Returns the calls still running,
    /// a <c>Release</c> still on its way counting as one; if none, ASP.NET lets it go itself.
    /// </summary>
    public int Retire(out bool first)
    {
        var active = InterlockedOr(ref state, RetiredFlag) & ~RetiredFlag;
        first = Interlocked.CompareExchange(ref retiredAt, Stopwatch.GetTimestamp(), 0) == 0;
        retired.TrySetResult(true);

        // none running; but if a refused request retired the slot first, the last call out may have claimed the Release
        // and not made it yet, and ASP.NET must wait for that as for a running call
        if (active == 0 && Interlocked.Exchange(ref released, 1) != 0)
            return 1;

        return active;
    }

    /// <summary>
    /// The AppDomain refused a request because it is going. Called while still inside a call, so that call's
    /// <see cref="Exit"/> lets it go.
    /// </summary>
    public void MarkRetired() => InterlockedOr(ref state, RetiredFlag);

    /// <summary>
    /// The AppDomain has unloaded.
    /// </summary>
    public void OnUnloaded()
    {
        InterlockedOr(ref state, RetiredFlag);
        retired.TrySetResult(true);
        unloaded.TrySetResult(true);
    }

    /// <summary>
    /// Hands a request to ASP.NET: 1 accepted, 0 refused because the AppDomain is going, -1 failed.
    /// </summary>
    public int ProcessRequest(byte* request, int length, long id) => ((delegate* unmanaged[Stdcall]<byte*, int, long, int>)Table->ProcessRequest)(request, length, id);

    /// <summary>
    /// As <see cref="ProcessRequest"/>, for a request of the host's own: see <see cref="NativeHostTable.WarmUp"/>.
    /// </summary>
    public int WarmUp(byte* request, int length, long id) => ((delegate* unmanaged[Stdcall]<byte*, int, long, int>)Table->WarmUp)(request, length, id);

    /// <summary>
    /// Whether ASP.NET has decided to unload the AppDomain, which it may do seconds before <see cref="Leaving"/> is asked.
    /// </summary>
    public bool IsGoing()
    {
        if (!TryEnter())
            return true;

        try
        {
            return ((delegate* unmanaged[Stdcall]<int>)Table->IsGoing)() != 0;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// Has the AppDomain, which serves on though ASP.NET has decided to unload it, make way for another that is about to be
    /// created: see <see cref="NativeHostTable.PrepareNext"/>. Does nothing once the AppDomain is going.
    /// </summary>
    public void PrepareNext() => Call(Table->PrepareNext);

    /// <summary>
    /// Has the AppDomain get ready to take over from such a one: see <see cref="NativeHostTable.TakeOver"/>. Does nothing once
    /// the AppDomain is going.
    /// </summary>
    public void TakeOver() => Call(Table->TakeOver);

    void Call(IntPtr entry)
    {
        if (!TryEnter())
            return;

        try
        {
            ((delegate* unmanaged[Stdcall]<void>)entry)();
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// Says how many requests may run in the AppDomain at once, each holding a thread: any number, if this isn't called before the
    /// first.
    /// </summary>
    public void LimitThreads(int count) => threads = new SemaphoreSlim(count);

    /// <summary>
    /// Completes with <c>true</c> once a request may run in the AppDomain, on a thread that <see cref="ReturnThread"/> then gives
    /// back for the next. That may never be, if the AppDomain goes before. Completes with <c>false</c>, having taken none, once
    /// <paramref name="cancellation"/> is cancelled, as the client has gone; or at once if as many requests wait already as
    /// the AppDomain lets wait (<see cref="QueueLimit"/>).
    /// </summary>
    public Task<bool> TakeThreadAsync(CancellationToken cancellation)
    {
        // without a look at the count first, .NET Framework's spins a while when there is none
        if (threads.CurrentCount > 0 && threads.Wait(0))
            return Taken;

        if (Interlocked.Increment(ref waiting) > QueueLimit)
        {
            Interlocked.Decrement(ref waiting);
            return Refused;
        }

        return WaitForThreadAsync(cancellation);
    }

    // not async: this class is unsafe code, which may not await
    Task<bool> WaitForThreadAsync(CancellationToken cancellation) => threads.WaitAsync(cancellation).ContinueWith(wait =>
    {
        Interlocked.Decrement(ref waiting);
        return wait.Status == TaskStatus.RanToCompletion;
    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>
    /// How many requests may wait at once for a thread, as many as ASP.NET's own queue would let wait for the application.
    /// </summary>
    public int QueueLimit => Table->RequestQueueLimit > 0 ? Table->RequestQueueLimit : int.MaxValue;

    public void ReturnThread() => threads.Release();

    static int InterlockedOr(ref int location, int value)
    {
#if NET
        return Interlocked.Or(ref location, value);
#else
        var current = Volatile.Read(ref location);
        while (true)
        {
            var previous = Interlocked.CompareExchange(ref location, current | value, current);
            if (previous == current)
                return previous;

            current = previous;
        }
#endif
    }

}
