using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The threads by themselves. Not beside other tests, whose applications use them too.
/// </summary>
[Collection(typeof(SerialCollection))]
public sealed class ApplicationThreadsTests
{

    static readonly AsyncLocal<string?> Local = new AsyncLocal<string?>();

    [DllImport("kernel32.dll")]
    static extern void GetCurrentThreadStackLimits(out UIntPtr low, out UIntPtr high);

    [Fact]
    public async Task ThreadHasHalfAMegabyteOfStack()
    {
        // as IIS gives one in a 64-bit process, where on .NET 10 it would have 1.5 MB, all of them committed
        Assert.Equal(512 * 1024, await ApplicationThreads.RunAsync(() =>
        {
            GetCurrentThreadStackLimits(out var low, out var high);
            return (int)(high.ToUInt64() - low.ToUInt64());
        }));
    }

    [Fact]
    public async Task FunctionRunsInItsCallersContext()
    {
        Local.Value = "a request's";
        var (local, isThreadPoolThread, thread) = await ApplicationThreads.RunAsync(() => (Local.Value, Thread.CurrentThread.IsThreadPoolThread, Thread.CurrentThread), onNewThread: true);
        Assert.Equal(("a request's", false), (local, isThreadPoolThread));

        // the thread, which is there because of that one, keeps nothing of it: the next function, run in no context, runs on it,
        // as the last to have had something to do goes first
        Task<(string?, Thread)> without;
        using (ExecutionContext.SuppressFlow())
            without = ApplicationThreads.RunAsync<(string?, Thread)>(() => (Local.Value, Thread.CurrentThread));

        Assert.Equal((null, thread), await without);
    }

    [Fact]
    public async Task WhatAwaitsItGoesOnOnTheThreadPool()
    {
        Assert.True(await ApplicationThreads.RunAsync(() => true).ContinueWith(_ => Thread.CurrentThread.IsThreadPoolThread, default, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
    }

    [Fact]
    public async Task ExceptionIsItsCallersAndTheThreadGoesOn()
    {
        var thread = 0;
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => ApplicationThreads.RunAsync(int () =>
        {
            thread = Thread.CurrentThread.ManagedThreadId;
            throw new InvalidOperationException("the function's");
        }));

        Assert.Equal("the function's", e.Message);
        Assert.Equal(thread, await ApplicationThreads.RunAsync(() => Thread.CurrentThread.ManagedThreadId));
    }

    [Fact]
    public async Task EachFunctionHasAThreadAtOnce()
    {
        var count = Environment.ProcessorCount * 8;
        using var all = new CountdownEvent(count);
        var threads = await Task.WhenAll(Enumerable.Range(0, count).Select(_ => ApplicationThreads.RunAsync(() =>
        {
            all.Signal();
            return all.Wait(TimeSpan.FromSeconds(30)) ? Thread.CurrentThread.ManagedThreadId : -1;
        })));

        Assert.DoesNotContain(-1, threads);
        Assert.Equal(count, threads.Distinct().Count());

        // and those that are there by now are used again, the last that had something to do first
        for (var i = 0; i < count; i++)
        {
            var thread = await ApplicationThreads.RunAsync(() => Thread.CurrentThread.ManagedThreadId);
            Assert.Contains(thread, threads);
            Assert.Equal(thread, await ApplicationThreads.RunAsync(() => Thread.CurrentThread.ManagedThreadId));
        }
    }

    /// <summary>
    /// A thread that has had nothing to run for a while ends, however many others go on.
    /// </summary>
    [Fact]
    public async Task ThreadThatIsNotNeededEnds()
    {
        var timeout = ApplicationThreads.IdleTimeout;
        ApplicationThreads.IdleTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            using var both = new CountdownEvent(2);
            var threads = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => ApplicationThreads.RunAsync(() =>
            {
                both.Signal();
                both.Wait(TimeSpan.FromSeconds(30));
                return Thread.CurrentThread;
            })));

            // one of them goes on as long as it has something to run
            var stopwatch = Stopwatch.StartNew();
            while (threads.Count(thread => thread.IsAlive) == 2 && stopwatch.Elapsed < TimeSpan.FromSeconds(30))
            {
                await ApplicationThreads.RunAsync(() => true);
                await Task.Delay(20);
            }

            Assert.Contains(threads, thread => !thread.IsAlive);

            // and what comes just as a thread ends still runs
            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(190 + i);
                Assert.True(await ApplicationThreads.RunAsync(() => true));
            }
        }
        finally
        {
            ApplicationThreads.IdleTimeout = timeout;
        }
    }

#if !NET

    /// <summary>
    /// Which an application can do to a thread it has run on, once its request has ended, and later.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThreadThatIsAbortedOrInterruptedAsItWaitsIsReplaced(bool interrupted)
    {
        for (var i = 0; i < 20; i++)
        {
            var thread = await ApplicationThreads.RunAsync(() => Thread.CurrentThread);
            await Task.Delay(i);
            if (interrupted)
                thread.Interrupt();
            else
                thread.Abort();

            // also as that one ends
            var next = ApplicationThreads.RunAsync(() => true);
            Assert.Same(next, await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(10))));
            Assert.True(await next);
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        }
    }

    /// <summary>
    /// Nothing is lost whenever that is: each function runs to its end, or the abort is what came of it.
    /// </summary>
    [Fact]
    public async Task EveryFunctionEndsWheneverItsThreadIsAborted()
    {
        // the one that each loop's last function ran on, until it is aborted
        var threads = new Thread?[8];
        var aborts = 0;
        var stopwatch = Stopwatch.StartNew();
        var aborting = Task.Run(() =>
        {
            var random = new Random(1);
            while (aborts < 500 && stopwatch.Elapsed < TimeSpan.FromSeconds(20))
            {
                if (Interlocked.Exchange(ref threads[random.Next(threads.Length)], null) is { } thread)
                {
                    thread.Abort();
                    aborts++;
                }

                Thread.SpinWait(random.Next(2000));
            }
        });

        var ran = 0;
        var aborted = 0;
        var all = Task.WhenAll(Enumerable.Range(0, threads.Length).Select(loop => Task.Run(async () =>
        {
            while (!aborting.IsCompleted)
            {
                try
                {
                    Volatile.Write(ref threads[loop], await ApplicationThreads.RunAsync(() =>
                    {
                        // an abort strikes as the thread waits next: in the middle of every other loop's functions, or after one
                        if (loop % 2 == 0)
                            Thread.Sleep(1);

                        return Thread.CurrentThread;
                    }));
                    Interlocked.Increment(ref ran);
                }
                catch (Exception e) when (e is ThreadAbortException or InvalidOperationException)
                {
                    Interlocked.Increment(ref aborted);
                }
            }
        })));

        Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(60))));
        await all;
        Assert.True(aborts >= 100 && aborted > 0 && ran > aborts, $"{aborts} aborts, {ran} functions ran, and {aborted} were aborted.");

        // and none is left that looks idle and isn't there
        for (var i = 0; i < 100; i++)
            Assert.True(await ApplicationThreads.RunAsync(() => true));
    }

#endif

    [Fact]
    public async Task ManyAfterEachOtherAllRun()
    {
        var sum = 0;
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 2000; i++)
                Interlocked.Add(ref sum, await ApplicationThreads.RunAsync(() => 1));
        })));

        Assert.Equal(32000, sum);
    }

}
