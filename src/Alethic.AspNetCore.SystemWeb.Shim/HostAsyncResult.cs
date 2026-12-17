using System;
using System.Runtime.ExceptionServices;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Something asked of the host that may have to wait, for more of the request's body or for room for the response, and
/// holds no thread meanwhile.
/// </summary>
sealed class HostAsyncResult : IAsyncResult
{

    readonly Func<bool, int> attempt;
    readonly WaitHandle signal;
    readonly AsyncCallback? callback;

    // guards the fields below it
    readonly object stateLock = new object();
    RegisteredWaitHandle? registration;
    ManualResetEvent? completed;
    bool isCompleted;

    int result;
    Exception? error;

    HostAsyncResult(Func<bool, int> attempt, WaitHandle signal, AsyncCallback? callback, object? state)
    {
        this.attempt = attempt;
        this.signal = signal;
        this.callback = callback;
        AsyncState = state;
    }

    /// <summary>
    /// Makes a first attempt here, and each other on a thread of the thread pool's.
    /// </summary>
    /// <param name="attempt">
    /// An attempt, told whether it is another: returns the result, or <see cref="NativeBridgeTable.Wait"/> to be made again
    /// once the host has set <paramref name="signal"/>. What it throws, <see cref="End"/> does.
    /// </param>
    /// <param name="signal">What the host sets.</param>
    /// <param name="callback">Called once there is a result.</param>
    /// <param name="state">The caller's own.</param>
    public static HostAsyncResult Begin(Func<bool, int> attempt, WaitHandle signal, AsyncCallback? callback, object? state)
    {
        var result = new HostAsyncResult(attempt, signal, callback, state);
        result.Attempt(again: false);
        return result;
    }

    public object? AsyncState { get; }

    public bool CompletedSynchronously { get; private set; }

    public bool IsCompleted
    {
        get
        {
            lock (stateLock)
                return isCompleted;
        }
    }

    public WaitHandle AsyncWaitHandle
    {
        get
        {
            lock (stateLock)
                return completed ??= new ManualResetEvent(isCompleted);
        }
    }

    void Attempt(bool again)
    {
        try
        {
            result = attempt(again);
            if (result == NativeBridgeTable.Wait)
            {
                // under the lock, which the callback takes first, as it may come at once
                lock (stateLock)
                    registration = ThreadPool.UnsafeRegisterWaitForSingleObject(signal, OnSignalled, null, Timeout.Infinite, true);

                return;
            }
        }
        catch (Exception e)
        {
            error = e;
        }

        CompletedSynchronously = !again;
        lock (stateLock)
        {
            isCompleted = true;
            completed?.Set();
        }

        callback?.Invoke(this);
    }

    void OnSignalled(object? state, bool timedOut)
    {
        lock (stateLock)
            registration!.Unregister(null);

        Attempt(again: true);
    }

    /// <summary>
    /// Waits for the result if there is none yet, and returns it, or throws what the attempt threw.
    /// </summary>
    public int End()
    {
        if (!IsCompleted)
            HostRequest.Wait(AsyncWaitHandle);

        if (error != null)
            ExceptionDispatchInfo.Capture(error).Throw();

        return result;
    }

}
