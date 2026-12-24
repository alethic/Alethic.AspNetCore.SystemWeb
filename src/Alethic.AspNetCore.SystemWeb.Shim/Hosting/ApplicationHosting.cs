using System;
using System.Collections.Generic;
using System.Linq;

using Alethic.AspNetCore.SystemWeb.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// A way of hosting an application, and the entry into it: how ASP.NET comes up in the AppDomain it creates for the
/// application, and what ends it. Each is a pipeline of steps, its own and the ones it shares with the others, which
/// <see cref="Start"/> runs. What comes out is the same for all: a <see cref="NativeHost"/> in the application's
/// AppDomain, whose entry points the host calls.
/// </summary>
abstract class ApplicationHosting
{

    /// <summary>
    /// The way of hosting a mode names, for one start.
    /// </summary>
    public static ApplicationHosting For(HostingMode mode) => mode switch
    {
        HostingMode.External => new ExternalHosting(HeedFileChanges),
        HostingMode.ExternalUnwatched => new ExternalHosting(IgnoreFileChanges),
        HostingMode.ExternalOverlapped => new ExternalHosting(AskBeforeUnloading),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a way of hosting an application."),
    };

    /// <summary>
    /// The pipeline, in the order its steps run. Each is inside the one before it, as with ASP.NET Core's middleware, and
    /// the last calls no next.
    /// </summary>
    protected abstract IEnumerable<HostingStep> Steps { get; }

    /// <summary>
    /// Hosts the application, by running the pipeline. Returns one of the codes <see cref="NativeBridgeTable.CreateHost"/>
    /// lists, with <see cref="HostingContext.Host"/> set if the host can call the application; throws if a step fails,
    /// once the steps before it have taken back what they can.
    /// </summary>
    public int Start(HostingContext context)
    {
        Func<int> run = () => throw new InvalidOperationException("The last step of a hosting pipeline has no next.");
        foreach (var step in Steps.Reverse())
        {
            var next = run;
            run = () => step(context, next);
        }

        return run();
    }

    /// <summary>
    /// Keeps how many threads .NET Framework's thread pool starts without delay, as an application or the host has set it,
    /// while ASP.NET comes up in an AppDomain; and the most it may have, and, as far as that lets it, no fewer than the
    /// applications on it ask for, once an application's requests run on it: see <see cref="ThreadPoolLimits.Keep"/>.
    /// </summary>
    protected static int KeepLimitsOfThreads(HostingContext context, Func<int> next) => ThreadPoolLimits.Keep(next, context.RequestsOnFrameworkPool, context.Token, context.VirtualPath, context.PhysicalPath);

    /// <summary>
    /// Publishes the application's values as the AppDomain's data, before the host may call it: see
    /// <see cref="NativeHost.PublishValues"/>. With none, it makes no call into the AppDomain.
    /// </summary>
    protected static int PublishValues(HostingContext context, Func<int> next)
    {
        if (context.ValuesLength > 0)
            context.Host!.PublishValues((long)context.Values, context.ValuesLength);

        return next();
    }

    /// <summary>
    /// Leaves it to ASP.NET what a change to the application's files does: mostly, it unloads the AppDomain. See
    /// <see cref="FileChanges"/>.
    /// </summary>
    protected static int HeedFileChanges(HostingContext context, Func<int> next)
    {
        context.Host!.HeedFileChanges();
        return next();
    }

    /// <summary>
    /// Has ASP.NET ignore changes to the application's files, from before its first request on, so that none of them ends
    /// the application. See <see cref="FileChanges"/>.
    /// </summary>
    protected static int IgnoreFileChanges(HostingContext context, Func<int> next)
    {
        context.Host!.IgnoreFileChanges();
        return next();
    }

    /// <summary>
    /// Has ASP.NET ask the host before it unloads the AppDomain, from now on, so that the host can have it serve until
    /// another has taken over. See <see cref="UnloadHold"/>.
    /// </summary>
    protected static int AskBeforeUnloading(HostingContext context, Func<int> next)
    {
        context.Host!.AskBeforeUnloading();
        return next();
    }

}
