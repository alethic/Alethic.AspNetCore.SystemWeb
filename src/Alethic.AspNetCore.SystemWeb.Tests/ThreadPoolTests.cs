using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The host's thread pool, for applications whose requests run on it: how many threads it starts without delay, and what the
/// log says when it runs nothing for a while. Not beside other tests, which the pool runs too, and which some of these hold up.
/// </summary>
[Collection(typeof(SerialCollection))]
public sealed class ThreadPoolTests
{

    /// <summary>
    /// How the host's line begins that what is queued to .NET 10's pool waits.
    /// </summary>
    const string HostsPoolWaits = "What is queued to .NET 10's thread pool has waited over a second for a thread";

    /// <summary>
    /// How the .NET Framework side's line begins that what the host queues to .NET Framework's pool waits, which only a
    /// .NET Framework host does: the server's own work, and the pages of the applications on that pool.
    /// </summary>
    const string FrameworksPoolWaits = "What the host queues to the .NET Framework thread pool has waited over two seconds for a thread";

    [Fact]
    public void MinPoolThreadsIsNoneTo32767()
    {
        var options = new SystemWebApplicationOptions();
        Assert.Equal(0, options.MinPoolThreads);
        options.MinPoolThreads = short.MaxValue;
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MinPoolThreads = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MinPoolThreads = short.MaxValue + 1);
        Assert.Equal(short.MaxValue, options.MinPoolThreads);
    }

    /// <summary>
    /// With <see cref="SystemWebThreads.Dedicated"/>, pages hold no thread of the pool's, so a minimum for it would do nothing
    /// for them: such a mapping fails, and starts nothing; and so does the first of a registered application.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MinPoolThreadsIsRefusedWithDedicatedThreads(bool registered)
    {
        ThreadPool.GetMinThreads(out var before, out _);
        var log = new LogCapture();
        Action<SystemWebApplicationOptions> configure = options =>
        {
            options.Threads = SystemWebThreads.Dedicated;
            options.MinPoolThreads = before + 50;
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await SiteHost.StartAsync((app, site) =>
            {
                if (registered)
                    app.MapSystemWebApplication("/", "site");
                else
                    app.MapSystemWeb("/", site, configure);
            }, log: log,
                register: registered ? (Action<IServiceCollection, string>)((services, site) => services.AddSystemWebApplication("site", "/", site, configure)) : null);
        });

        Assert.Contains($"can't have a MinPoolThreads of {before + 50} with its Threads at Dedicated", error.Message);
        Assert.Contains("Set its Threads to ThreadPool, or leave MinPoolThreads at 0.", error.Message);
        Assert.Empty(log.AppIds);
        ThreadPool.GetMinThreads(out var after, out _);
        Assert.Equal(before, after);
    }

    /// <summary>
    /// With <see cref="SystemWebThreads.ThreadPool"/>, the host's pool starts as many threads without delay as the most that an
    /// application of the process asks for, whichever asks for less: on .NET 10, .NET 10's pool, as the application is mapped;
    /// on .NET Framework, the one pool once ASP.NET has come up, and again as it comes up for another, which lowers it, one on
    /// dedicated threads included. The log says what each application asks for, and the most.
    /// </summary>
    [Fact]
    public async Task PoolStartsTheMostThreadsThatAnApplicationAsksFor()
    {
        ThreadPool.GetMinThreads(out var before, out var ports);
        var most = before + 24;
        try
        {
            await using var host = await SiteHost.StartAsync((app, site) =>
            {
                app.MapSystemWeb("/other", site, options =>
                {
                    options.Threads = SystemWebThreads.ThreadPool;
                    options.MinPoolThreads = most;
                    options.StartImmediately = false;
                });
                app.MapSystemWeb("/dedicated", site, options =>
                {
                    options.Threads = SystemWebThreads.Dedicated;
                    options.StartImmediately = false;
                });
                app.MapSystemWeb("/", site, options =>
                {
                    options.Threads = SystemWebThreads.ThreadPool;
                    options.MinPoolThreads = most - 10;
                });
            });

            await host.Client.GetStringAsync("/other/Ping.ashx");
            ThreadPool.GetMinThreads(out var threads, out _);
            Assert.True(threads >= most, $"The pool starts {threads} threads without delay, where {most} were asked for.");

            // ASP.NET lowers it as it comes up for an application whose requests don't run on the pool too
            await host.Client.GetStringAsync("/dedicated/Ping.ashx");
            ThreadPool.GetMinThreads(out threads, out _);
            Assert.True(threads >= most, $"With /dedicated up, the pool starts {threads} threads without delay, not {most}.");

            foreach (var (path, asked) in new[] { ("/", most - 10), ("/other", most) })
            {
                var started = Assert.Single(host.Log.Records, record => record.EventId.Id == 306 && Equals(Value(record, "VirtualPath"), path));
                Assert.Equal(asked, Value(started, "MinPoolThreads"));
                Assert.Equal(most, Value(started, "MostMinPoolThreads"));
                Assert.True((int)Value(started, "MinThreads")! >= most, started.Message);
            }
        }
        finally
        {
            await ForgetMinimumAsync(before, ports);
        }
    }

#if !NET

    /// <summary>
    /// A maximum below the most that an application asks for keeps .NET Framework's pool from starting that many threads
    /// without delay, but not from starting as many as it may have: the library asks for no minimum above the maximum, which
    /// the pool would refuse whole, and keep the one per processor that ASP.NET sets as it comes up.
    /// </summary>
    [Fact]
    public async Task PoolStartsAsManyThreadsAsItMayHaveWhenAnApplicationAsksForMore()
    {
        ThreadPool.GetMinThreads(out var before, out var ports);
        ThreadPool.GetMaxThreads(out _, out var maximumPorts);

        // above the 100 per processor that ASP.NET sets as it comes up, so that the pool has the host's again: the library puts
        // back the higher of the two
        var lowered = Math.Max(before, 100 * Environment.ProcessorCount) + 10;
        var asked = lowered + 50;
        try
        {
            Assert.True(ThreadPool.SetMaxThreads(lowered, maximumPorts));
            await using var host = await SiteHost.StartAsync(configure: options =>
            {
                options.Threads = SystemWebThreads.ThreadPool;
                options.MinPoolThreads = asked;
            });

            await host.Client.GetStringAsync("/Ping.ashx");
            ThreadPool.GetMinThreads(out var threads, out _);
            ThreadPool.GetMaxThreads(out var most, out _);
            Assert.True(most >= lowered, $"The pool may have {most} threads, not the {lowered} the host let it have.");

            // as many as it may have, not the one per processor that ASP.NET set, as it would were all of it refused
            Assert.Equal(most, threads);
        }
        finally
        {
            // the minimum first, as the pool refuses a maximum below it; then the host's maximum, as the process began with it,
            // since one read once ASP.NET has come up may be ASP.NET's; both before ASP.NET comes up again, as the
            // .NET Framework side takes the limits it finds then for the host's
            ThreadPool.SetMinThreads(before, ports);
            ThreadPool.SetMaxThreads(Suite.PoolMaximum, maximumPorts);
            await ForgetMinimumAsync(before, ports);
        }
    }

#endif

#if NET

    /// <summary>
    /// The library raises no maximum of .NET 10's pool, which is 32767 unless the host lowers it: for a minimum above it, which
    /// the pool would refuse, the pool starts as many threads as it may have, and the log says that it keeps less, and why, as
    /// the application is mapped.
    /// </summary>
    [Fact]
    public async Task LogSaysWhenThePoolKeepsALowerMinimum()
    {
        ThreadPool.GetMinThreads(out var before, out var ports);
        ThreadPool.GetMaxThreads(out var maximum, out var maximumPorts);
        var lower = Math.Max(before, Environment.ProcessorCount) + 100;
        Assert.True(ThreadPool.SetMaxThreads(lower, maximumPorts));
        try
        {
            await using var host = await SiteHost.StartAsync(configure: options =>
            {
                options.Threads = SystemWebThreads.ThreadPool;
                options.MinPoolThreads = lower + 1;
            });

            var warning = Assert.Single(host.Log.Records, record => record.EventId.Id == 307);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.StartsWith($".NET 10's thread pool starts {lower} worker threads without delay, not the {lower + 1} that the ASP.NET application for / at ", warning.Message);
            Assert.Contains($"and has {lower} at most: the pool refuses a minimum above its maximum, which the library leaves as the host has it.", warning.Message);
            ThreadPool.GetMinThreads(out var after, out _);
            Assert.Equal(lower, after);
        }
        finally
        {
            ThreadPool.SetMaxThreads(maximum, maximumPorts);
            await ForgetMinimumAsync(before, ports);
        }
    }

    /// <summary>
    /// Once an application runs on .NET 10's pool, the host watches that pool, and says when what is queued to it waits over a
    /// second, with how it stands, how many calls into ASP.NET run, and what to raise; and then how long that waited.
    /// </summary>
    [Fact]
    public async Task LogSaysWhenTheHostsPoolRunsNothingForASecond()
    {
        using var pages = new WaitingPages();
        await using var host = await SiteHost.StartAsync(configure: options => options.Threads = SystemWebThreads.ThreadPool);
        await WaitOutAsync(HostsPoolWaits);
        var page = host.Client.GetAsync(pages.Url);
        try
        {
            await WaitForAsync(() => pages.Count > 0, "the page to run");
            Assert.True(await HoldThePoolAsync(() => host.Log.Entries.Any(entry => entry.Contains(HostsPoolWaits))), "Nothing said that the pool kept what was queued waiting.");
        }
        finally
        {
            await pages.GoAsync(page);
        }

        var waits = Assert.Single(host.Log.Records, record => record.Message.StartsWith(HostsPoolWaits, StringComparison.Ordinal));
        Assert.Equal(308, waits.EventId.Id);
        Assert.Equal(LogLevel.Warning, waits.Level);
        Assert.Contains(" Raise MinPoolThreads, in the options of an application on the thread pool, ", waits.Message);
        Assert.True((int)Value(waits, "Calls")! > 0, waits.Message);

        await WaitForAsync(() => host.Log.Records.Any(record => record.EventId.Id == 309), "how long it waited");
        var ran = host.Log.Records.First(record => record.EventId.Id == 309);
        Assert.True((double)Value(ran, "Seconds")! >= 1, ran.Message);
    }

#else

    /// <summary>
    /// On a .NET Framework host, the .NET Framework side watches what the host queues to .NET Framework's pool too, the server's
    /// own work and the pages of the applications on that pool, and says when that waits over two seconds: with how many calls
    /// into ASP.NET run, as the host counts them, and, with an application's requests on that pool, naming the option; and then
    /// how long that waited.
    /// </summary>
    [Fact]
    public async Task LogSaysWhenWhatTheHostQueuesWaits()
    {
        using var pages = new WaitingPages();
        await using var host = await SiteHost.StartAsync(configure: options => options.Threads = SystemWebThreads.ThreadPool);
        await WaitOutAsync(FrameworksPoolWaits);
        var page = host.Client.GetAsync(pages.Url);
        try
        {
            await WaitForAsync(() => pages.Count > 0, "the page to run");
            Assert.True(await HoldThePoolAsync(Logged), "Nothing said that the pool kept what was queued waiting.");
        }
        finally
        {
            await pages.GoAsync(page);
        }

        var waits = Assert.Single(host.Log.Records, record => record.Message.StartsWith(FrameworksPoolWaits, StringComparison.Ordinal));
        Assert.Equal(418, waits.EventId.Id);
        Assert.Equal(LogLevel.Warning, waits.Level);
        var calls = Regex.Match(waits.Message, @" (\d+) calls into ASP\.NET run now, ");
        Assert.True(calls.Success && Number(calls, 1) > 0, waits.Message);
        Assert.Contains(" Raise MinPoolThreads, in the options of an application on the thread pool, ", waits.Message);
        await WaitForAsync(() => host.Log.Records.Any(record => record.EventId.Id == 419), "how long it waited");

        bool Logged() => host.Log.Entries.Any(entry => entry.Contains(FrameworksPoolWaits));
    }

#endif

    /// <summary>
    /// On either host, the .NET Framework side watches what each ASP.NET AppDomain queues to .NET Framework's pool, which serves
    /// the queue of each AppDomain in turn, and says when that waits over two seconds, in the log of the AppDomain's
    /// application: naming the AppDomain, with how the pool stands, how many calls into it and into ASP.NET run, and what the
    /// application can do; and then how long that waited. The page holds its AppDomain's queue itself, so that what is queued
    /// there waits behind its work however many threads the pool may have; and each AppDomain's line comes once a minute at
    /// most, so a new AppDomain's waits out no other test's.
    /// </summary>
    [Fact]
    public async Task LogSaysWhenWhatAnAppDomainQueuesWaits()
    {
        using var pages = new WaitingPages();
        await using var host = await SiteHost.StartAsync();

        // started immediately, the AppDomain has said that it is up by now, with the host's token for it, which its lines carry
        var up = Assert.Single(host.Log.Records, record => record.EventId.Id == 403);
        var token = (long)Value(up, "Token")!;
        var appDomain = Regex.Match(up.Message, @"^ASP\.NET AppDomain (\S+) up for ").Groups[1].Value;

        // the page keeps 8 more items queued in its AppDomain than have begun, each holding its thread, so that what the probe
        // queues there next waits for the pool to add 8 threads or more, one or two a second at best. The test waits on a
        // thread of its own, started with nothing awaited first: on a .NET Framework host what it queues waits for its turn at
        // the pool too
        var page = host.Client.GetAsync($"{pages.Url}&keep=8");
        var logged = await GoOnceAsync(pages, () => pages.Count > 0 && Logged(451).Any());
        await pages.GoAsync(page);
        Assert.True(logged, "Nothing said that the pool kept what the AppDomain queued waiting.");

        var waits = Assert.Single(Logged(451));
        Assert.Equal(LogLevel.Warning, waits.Level);
        Assert.Equal("/", Value(waits, "VirtualPath"));
        Assert.StartsWith($"What ASP.NET AppDomain {appDomain} (host {token}) queues to the .NET Framework thread pool has waited over two seconds for a thread: ", waits.Message);

        // below its maximum, at which the line would advise otherwise: ASP.NET's 100 per processor, or with ThreadPool on a
        // .NET Framework host the host's, which the library puts back
        var pool = Regex.Match(waits.Message, @": (\d+) of its threads are busy, of the (\d+) it may have, ");
        Assert.True(pool.Success && Number(pool, 1) < Number(pool, 2), waits.Message);
        var calls = Regex.Match(waits.Message, @" (\d+) calls into this AppDomain run now, of (\d+) into ASP\.NET\.");
        Assert.True(calls.Success && Number(calls, 1) >= 1 && Number(calls, 1) <= Number(calls, 2), waits.Message);

        // as the application's own requests run: on .NET Framework's pool only with ThreadPool on a .NET Framework host
#if NET
        Assert.Contains(" ThreadPool.SetMinThreads in its Application_Start ", waits.Message);
#else
        Assert.Contains(Suite.Threads == SystemWebThreads.ThreadPool ? " Raise this application's MinPoolThreads " : " ThreadPool.SetMinThreads in its Application_Start ", waits.Message);
#endif

        await WaitForAsync(() => Logged(452).Any(), "how long it waited");
        var ran = Assert.Single(Logged(452));
        Assert.Equal(LogLevel.Information, ran.Level);
        Assert.StartsWith($"What ASP.NET AppDomain {appDomain} (host {token}) queued to the .NET Framework thread pool ran after ", ran.Message);
        var seconds = Regex.Match(ran.Message, @" ran after (\d+\.\d) s\.$");
        Assert.True(seconds.Success && double.Parse(seconds.Groups[1].Value, CultureInfo.InvariantCulture) >= 2, ran.Message);

#if NET
        // a .NET 10 host queues nothing to .NET Framework's pool, and nothing watches the default AppDomain's queue there
        Assert.Empty(LogCapture.EntriesOfEveryHost(FrameworksPoolWaits));
#endif

        LogCapture.Record[] Logged(int eventId) => host.Log.Records.Where(record => record.EventId.Id == eventId && Equals(Value(record, "Token"), token)).ToArray();
    }

    /// <summary>
    /// A named value of a line, as it was logged.
    /// </summary>
    static object? Value(LogCapture.Record record, string name) => record.Values.FirstOrDefault(value => value.Key == name).Value;

    /// <summary>
    /// A number in a line, as a group of <paramref name="match"/> found it.
    /// </summary>
    static int Number(Match match, int group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

#if NET

    /// <summary>
    /// Has the process forget what its applications have asked of the pool, and the pool start <paramref name="threads"/>
    /// without delay again.
    /// </summary>
    static Task ForgetMinimumAsync(int threads, int ports)
    {
        ThreadPoolMinimum.Reset();
        ThreadPool.SetMinThreads(threads, ports);
        return Task.CompletedTask;
    }

#else

    /// <summary>
    /// Has the process forget what its applications have asked of the pool, and the pool start <paramref name="threads"/>
    /// without delay again: the .NET Framework side forgets it as ASP.NET next comes up, for an application that asks for none.
    /// </summary>
    static async Task ForgetMinimumAsync(int threads, int ports)
    {
        ThreadPoolMinimum.Reset();
        await using (await SiteHost.StartAsync(configure: options => options.Threads = SystemWebThreads.Dedicated))
        {

        }

        ThreadPool.SetMinThreads(threads, ports);
    }

#endif

    /// <summary>
    /// Waits until a probe that has logged <paramref name="text"/> may log it again, a minute after it last did, whichever host
    /// of the process that went to.
    /// </summary>
    static async Task WaitOutAsync(string text)
    {
        if (LogCapture.SinceLastOfEveryHost(text) is { } since && since < TimeSpan.FromSeconds(61))
            await Task.Delay(TimeSpan.FromSeconds(61) - since);
    }

    /// <summary>
    /// Holds every thread of the host's thread pool, from a thread of the test's own, until <paramref name="done"/>, or for 75
    /// seconds at most, which outlasts a probe's minute: has work that waits queued to the pool, a few more than it runs, and
    /// more for each that it runs, so that whatever else is queued waits behind them; then lets it all go. Returns whether
    /// <paramref name="done"/> came.
    /// </summary>
    static Task<bool> HoldThePoolAsync(Func<bool> done) => Task.Factory.StartNew(() =>
    {
        var go = new ManualResetEvent(false);
        var queued = 0;
        var running = 0;
        var ended = 0;
        try
        {
            for (var stopwatch = Stopwatch.StartNew(); !done(); Thread.Sleep(20))
            {
                if (stopwatch.Elapsed > TimeSpan.FromSeconds(75))
                    return false;

                for (; queued - Volatile.Read(ref running) < 8; queued++)
                {
                    ThreadPool.UnsafeQueueUserWorkItem(_ =>
                    {
                        Interlocked.Increment(ref running);
                        go.WaitOne();
                        Interlocked.Increment(ref ended);
                    }, null);
                }
            }

            return true;
        }
        finally
        {
            go.Set();

            // once each has run, as each waits on it; were one never to, the event stays
            if (SpinWait.SpinUntil(() => Volatile.Read(ref ended) == queued, TimeSpan.FromMinutes(1)))
                go.Dispose();
        }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>
    /// Waits, on a thread of the test's own, until <paramref name="done"/>, or for 60 seconds at most, and then lets
    /// <paramref name="pages"/> go on, however that went: for pages that hold the pool's threads, which on a .NET Framework
    /// host are the test's too. Returns whether <paramref name="done"/> came.
    /// </summary>
    static Task<bool> GoOnceAsync(WaitingPages pages, Func<bool> done) => Task.Factory.StartNew(() =>
    {
        try
        {
            for (var stopwatch = Stopwatch.StartNew(); !done(); Thread.Sleep(50))
            {
                if (stopwatch.Elapsed > TimeSpan.FromSeconds(60))
                    return false;
            }

            return true;
        }
        finally
        {
            pages.Go();
        }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    static async Task WaitForAsync(Func<bool> done, string what, int seconds = 30)
    {
        for (var stopwatch = Stopwatch.StartNew(); !done(); await Task.Delay(50))
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(seconds), $"Waited in vain for {what}.");
    }

}
