using System;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Interop;

/// <summary>
/// One request as the host knows it: all that this side asks of the host for the request, and hands it, goes through here.
/// Once the request has ended nothing does, on whichever thread an application still tries, as the host may then have freed
/// the request's ID.
/// </summary>
sealed unsafe class HostRequest
{

    readonly long id;

    // guards the fields below it, and the calls, none of which takes long
    readonly object callLock = new object();
    ManualResetEvent? bodyReady;
    ManualResetEvent? room;
    bool ended;

    /// <param name="id">The host's ID of the request.</param>
    /// <param name="token">The host's token of the AppDomain the request is in.</param>
    public HostRequest(long id, long token)
    {
        this.id = id;
        Token = token;
    }

    /// <summary>
    /// The host's token of the AppDomain the request is in, which the log names it by.
    /// </summary>
    public long Token { get; }

    /// <summary>
    /// What the host sets once there is more of the body to read, after <see cref="ReadBody"/> has returned
    /// <see cref="NativeBridgeTable.Wait"/>; and the end of the request.
    /// </summary>
    public WaitHandle BodyReady => Get(ref bodyReady);

    /// <summary>
    /// What the host sets once there is room for more of the response, after <see cref="Flush"/> has returned
    /// <see cref="NativeBridgeTable.Wait"/>; and the end of the request.
    /// </summary>
    public WaitHandle Room => Get(ref room);

    ManualResetEvent Get(ref ManualResetEvent? e)
    {
        lock (callLock)
            return e ??= new ManualResetEvent(ended);
    }

    /// <summary>
    /// Waits for <see cref="BodyReady"/> or <see cref="Room"/>, which is to wait for the client, and so may take long.
    /// Meanwhile the thread pool has room for another thread in the place of this one, if it is the pool's: see
    /// <see cref="ThreadPoolLimits"/>.
    /// </summary>
    public static void Wait(WaitHandle handle)
    {
        var told = false;
        try
        {
            if (handle.WaitOne(0))
                return;

            // told and known to be, or neither: nothing interrupts a finally
            try
            {

            }
            finally
            {
                if (Thread.CurrentThread.IsThreadPoolThread)
                {
                    HostCallbacks.ThreadWaits(1);
                    told = true;
                }
            }

            handle.WaitOne();
        }
        catch (ObjectDisposedException)
        {
            // the request has ended: what is tried next says so
        }
        finally
        {
            if (told)
                HostCallbacks.ThreadWaits(-1);
        }
    }

    /// <summary>
    /// Reads on in the request's body: see <see cref="NativeBridgeTable.ReadBody"/>. The caller has checked the range.
    /// </summary>
    public int ReadBody(byte[] buffer, int offset, int size)
    {
        var ready = BodyReady;
        lock (callLock)
        {
            if (ended)
                throw new InvalidOperationException("The request has ended.");

            fixed (byte* p = buffer)
                return HostCallbacks.ReadBody(id, p + offset, size, ready.SafeWaitHandle.DangerousGetHandle());
        }
    }

    /// <summary>
    /// Hands over the next part of the response: see <see cref="NativeBridgeTable.Flush"/>. If that is the end of the
    /// request, nothing follows it.
    /// </summary>
    public int Flush(NativeFlush* flush)
    {
        lock (callLock)
        {
            if (ended)
                return NativeBridgeTable.ClientGone;

            var result = NativeBridgeTable.GoOn;

            // the end, and knowing of it, are one: nothing interrupts a finally
            try
            {

            }
            finally
            {
                result = HostCallbacks.Flush(id, flush);
                if (flush->End != 0)
                    End();
            }

            return result;
        }
    }

    /// <summary>
    /// What became of a flush that had to wait for <see cref="Room"/>, once it has it: see
    /// <see cref="NativeBridgeTable.FinishFlush"/>.
    /// </summary>
    public int FinishFlush()
    {
        lock (callLock)
            return ended ? NativeBridgeTable.ClientGone : HostCallbacks.FinishFlush(id);
    }

    /// <summary>
    /// Ends the request, if it has not ended yet, by telling the host that the response could not be handed over, whatever of it
    /// was by then. Throws nothing in a <c>catch</c>, where nothing aborts the thread.
    /// </summary>
    public void Fail()
    {
        var flush = new NativeFlush() { StatusCode = -1, End = 1 };
        while (true)
        {
            try
            {
                Flush(&flush);
                return;
            }
            catch (ThreadInterruptedException)
            {
                // which an application may have done to the thread at any time before, and waiting for the lock hears of. But
                // this must not be lost, or the host would wait for it for ever
            }
        }
    }

    void End()
    {
        ended = true;

        // whoever waits in vain goes on
        Release(bodyReady);
        Release(room);
    }

    static void Release(ManualResetEvent? e)
    {
        e?.Set();
        e?.Dispose();
    }

    public bool IsClientConnected()
    {
        lock (callLock)
            return !ended && HostCallbacks.IsClientConnected(id);
    }

    /// <summary>
    /// ASP.NET's <c>Response.Close()</c>: takes effect after the flushes before it.
    /// </summary>
    public void CloseConnection()
    {
        lock (callLock)
            if (!ended)
                HostCallbacks.CloseConnection(id);
    }

}
