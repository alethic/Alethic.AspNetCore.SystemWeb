using System;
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
    int state;
    int released;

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

    public bool IsRetired => (Volatile.Read(ref state) & RetiredFlag) != 0;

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
    /// ASP.NET says the AppDomain is going. Returns the calls still running, a <c>Release</c> still on its way counting
    /// as one; if none, ASP.NET lets it go itself.
    /// </summary>
    public int Retire()
    {
        var active = InterlockedOr(ref state, RetiredFlag) & ~RetiredFlag;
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
