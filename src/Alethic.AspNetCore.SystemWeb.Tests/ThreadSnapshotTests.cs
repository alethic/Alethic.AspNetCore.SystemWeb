using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Interop;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What the suite compares of a thread before and after each call that hands ASP.NET a request, on a thread of the test's
/// own.
/// </summary>
public sealed class ThreadSnapshotTests
{

    [DllImport("advapi32.dll", ExactSpelling = true)]
    static extern bool ImpersonateSelf(int level);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    static extern bool RevertToSelf();

    /// <summary>
    /// The suite has every call compared, as <see cref="Suite"/> sets up before the first test: without that, a call
    /// that left its thread changed would pass unseen.
    /// </summary>
    [Fact]
    public void EveryCallIsCompared() => Assert.True(ThreadSnapshot.CompareEveryCall);

    [Fact]
    public void NothingChangedIsNothing() => Assert.Null(OnThread(() => ThreadSnapshot.Take().ChangesIn(ThreadSnapshot.Take())));

    [Fact]
    public void EachChangeIsNamed()
    {
        var changes = OnThread(() =>
        {
            var before = ThreadSnapshot.Take();
            var thread = Thread.CurrentThread;
            thread.Name = "changed";
            thread.Priority = ThreadPriority.BelowNormal;
            thread.IsBackground = false;
            thread.CurrentCulture = new CultureInfo("fo-FO");
            thread.CurrentUICulture = new CultureInfo("fo-FO");
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            Assert.True(ImpersonateSelf(2));
            try
            {
                return before.ChangesIn(ThreadSnapshot.Take());
            }
            finally
            {
                RevertToSelf();
            }
        });

        Assert.NotNull(changes);
        Assert.Contains("priority: 0 -> -1", changes);
#if !NET
        // Windows' locale for the thread, which only .NET Framework's culture sets
        Assert.Contains(" -> 1080; impersonating: ", changes);
#endif
        Assert.Contains("impersonating: none -> logon ", changes);
        Assert.Contains("name: none -> changed", changes);
        Assert.Contains("managed priority: Normal -> BelowNormal", changes);
        Assert.Contains("background: True -> False", changes);
        Assert.Contains("culture: ", changes);
        Assert.Contains(" -> fo-FO; UI culture: ", changes);
        Assert.Contains("synchronization context: none -> System.Threading.SynchronizationContext", changes);
    }

    /// <summary>
    /// The same culture again, or the same context, is no change; another context is.
    /// </summary>
    [Fact]
    public void ObjectsAreComparedAsThemselves()
    {
        var changes = OnThread(() =>
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("fo-FO");
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            var before = ThreadSnapshot.Take();
            Thread.CurrentThread.CurrentCulture = new CultureInfo("fo-FO");
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            return before.ChangesIn(ThreadSnapshot.Take());
        });

        Assert.Equal("synchronization context: System.Threading.SynchronizationContext -> System.Threading.SynchronizationContext", changes);
    }

    /// <summary>
    /// Runs <paramref name="function"/> on a thread of its own, in the background, which nothing else uses.
    /// </summary>
    static T OnThread<T>(Func<T> function)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = function();
            }
            catch (Exception e)
            {
                failure = e;
            }
        })
        { IsBackground = true };
        thread.Start();
        thread.Join();
        if (failure != null)
            throw new InvalidOperationException("It failed on its thread.", failure);

        return result;
    }

}
