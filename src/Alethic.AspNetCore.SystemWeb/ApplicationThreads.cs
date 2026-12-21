using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// The dedicated threads that applications run on, as many as it takes. An application holds one for as long as it likes,
/// waiting for a database say, and that holds up nothing else. On the thread pool it would. The server works there, and stands
/// still once pages have all its threads; and so do the tasks that pages start themselves, and wait for, which would be behind
/// the next pages in the pool's queue. An application's AppDomains are created on these, whichever threads run its requests,
/// but for the first with <see cref="SystemWebApplicationOptions.StartImmediately"/>, which is created on the thread that maps
/// the application; and a request's attempt after one that failed runs here, even with
/// <see cref="SystemWebThreads.ThreadPool"/>.
/// </summary>
/// <remarks>
/// On .NET Framework an application can abort such a thread, or interrupt it, and do so late, once its request has ended.
/// Whenever that is, the thread may end of it, but nothing it was given to run is lost, nor anybody left waiting for that.
/// </remarks>
static class ApplicationThreads
{

    /// <summary>
    /// How long a thread waits for something to run before it ends.
    /// </summary>
    internal static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The most stack for each: half a megabyte, as IIS gives a thread in a 64-bit process, and twice what it gives in a 32-bit
    /// one. The .NET Framework runtime commits all of it for a thread of .NET 10's that enters it, and .NET 10 would give one
    /// 1.5 MB; in a 32-bit process some 550 of those would take all the address space, and the process would end.
    /// </summary>
    internal const int StackSize = 512 * 1024;

    // the threads that have nothing to run. The last to join them goes first, so that those not needed can end
    static readonly List<Worker> idle = new List<Worker>();

    /// <summary>
    /// Runs a function on one of the threads, in the caller's <see cref="ExecutionContext"/>. What awaits it goes on on the
    /// thread pool. Throws if there is no thread for it and none can be started.
    /// </summary>
    /// <param name="function">The function.</param>
    /// <param name="onNewThread">
    /// Whether to start a thread for it, rather than take one that an application's code has run on, and may have aborted.
    /// </param>
    public static Task<T> RunAsync<T>(Func<T> function, bool onNewThread = false)
    {
        var work = new Work<T>(function);
        Run(work, onNewThread);
        return work.Task;
    }

    /// <summary>
    /// Starts a thread in no context: not in that of the request that happens to need it, which would live as long as the
    /// thread does, nor as whom that request impersonates, should .NET Framework's <c>alwaysFlowImpersonationPolicy</c> have
    /// the thread's account flow.
    /// </summary>
    public static void StartInNoContext(Thread thread)
    {
#if NET
        thread.UnsafeStart();
#else
        if (ExecutionContext.IsFlowSuppressed())
        {
            thread.Start();
            return;
        }

        using (ExecutionContext.SuppressFlow())
            thread.Start();
#endif
    }

    /// <summary>
    /// Runs a function that starts an application: on a new thread, and in no context, as it is not to start as the user whose
    /// request happens to need it, should the host impersonate them.
    /// </summary>
    public static Task<T> StartAsync<T>(Func<T> function)
    {
        if (ExecutionContext.IsFlowSuppressed())
            return RunAsync(function, onNewThread: true);

        using (ExecutionContext.SuppressFlow())
            return RunAsync(function, onNewThread: true);
    }

    static void Run(Work work, bool onNewThread = false)
    {
        Worker? worker = null;
        lock (idle)
        {
            if (idle.Count > 0 && !onNewThread)
            {
                worker = idle[idle.Count - 1];
                idle.RemoveAt(idle.Count - 1);
                worker.Work = work;
            }
        }

        if (worker != null)
            worker.Wake();
        else
            new Worker() { Work = work }.Start();
    }

    /// <summary>
    /// Something to run, and who waits for it.
    /// </summary>
    abstract class Work
    {

        /// <summary>
        /// Runs it, and keeps what comes of it.
        /// </summary>
        public abstract void Run();

        /// <summary>
        /// Tells who waits for it what came of it.
        /// </summary>
        public abstract void Complete();

        /// <summary>
        /// Tells who waits for it that it won't run.
        /// </summary>
        public abstract void Fail(Exception e);

    }

    sealed class Work<T> : Work
    {

        readonly TaskCompletionSource<T> source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly ExecutionContext? context = ExecutionContext.Capture();
        readonly Func<T> function;
        T result = default!;
        Exception? error;
        bool finished;

        public Work(Func<T> function)
        {
            this.function = function;
        }

        public Task<T> Task => source.Task;

        public override void Run()
        {
            try
            {
                if (context == null)
                    RunFunction();
                else
                    ExecutionContext.Run(context, work => ((Work<T>)work!).RunFunction(), this);
            }
            catch (Exception e)
            {
                error = e;
            }
        }

        void RunFunction()
        {
            result = function();
            finished = true;
        }

        public override void Complete()
        {
            if (finished)
                source.TrySetResult(result);
            else
                source.TrySetException(error ?? new InvalidOperationException("The thread was aborted."));
        }

        public override void Fail(Exception e) => source.TrySetException(e);

    }

    /// <summary>
    /// One of the threads.
    /// </summary>
    sealed class Worker
    {

        /// <summary>
        /// What it has to run. Set with the lock on those that have nothing, as it is taken from among them.
        /// </summary>
        public volatile Work? Work;

        public void Start()
        {
            // without a name, as on .NET Framework the application may want to give it one
            StartInNoContext(new Thread(Loop, StackSize) { IsBackground = true });
        }

        public void Wake()
        {
            lock (this)
                Monitor.Pulse(this);
        }

        void Loop()
        {
            try
            {
                do
                {
                    RunWork();
                }
                while (WaitForWork());
            }
            catch (Exception e)
            {
                // an application's doing, mostly: see ApplicationThreads. Said for no host in particular, as the thread is the
                // process's, and its last request may have been any application's. Nothing may leave the thread, which would end
                // the process
                try
                {
                    HostBridge.Logs?.Threads.ThreadEnded(e is ThreadAbortException ? "a thread abort" : e is ThreadInterruptedException ? "a thread interrupt" : e.GetType().FullName!);
                }
                catch
                {

                }
            }
            finally
            {
                Leave();
            }
        }

        void RunWork()
        {
            var work = Work!;
            try
            {
                work.Run();
            }
            finally
            {
                // an abort waits for the end of a finally. First the thread has nothing to run, as who hears of this one's end
                // may have something else
                Work = null;
                try
                {
                    lock (idle)
                        idle.Add(this);
                }
                finally
                {
                    work.Complete();
                }
            }
        }

        /// <summary>
        /// Returns <c>false</c> once it has had nothing to run for too long.
        /// </summary>
        bool WaitForWork()
        {
            lock (this)
            {
                // once it is no longer among those that have nothing, it has something
                while (Work == null)
                    if (!Monitor.Wait(this, IdleTimeout) && TryLeave())
                        return false;

                return true;
            }
        }

        bool TryLeave()
        {
            var left = false;
            try
            {

            }
            finally
            {
                // where no abort can leave the list half changed
                lock (idle)
                    left = idle.Remove(this);
            }

            return left;
        }

        /// <summary>
        /// The thread ends. What it was given meanwhile goes to another.
        /// </summary>
        void Leave()
        {
            for (var left = false; !left;)
            {
                try
                {
                    lock (idle)
                        idle.Remove(this);

                    left = true;
                }
                catch (ThreadInterruptedException)
                {
                    // as it waited for the lock
                }
            }

            // nobody gives it anything from here on
            if (Work is not { } given)
                return;

            try
            {
                Run(given);
            }
            catch (Exception e)
            {
                given.Fail(e);
            }
        }

    }

}
