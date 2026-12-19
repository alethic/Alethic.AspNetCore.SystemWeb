using System;
using System.Reflection;
using System.Threading;
using System.Web;
using System.Web.Hosting;

using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// Stands between ASP.NET's decision to unload this AppDomain and the unloading, which it can hold off. The AppDomain
/// serves as before until then.
/// </summary>
/// <remarks>
/// ASP.NET begins a shutdown by taking the AppDomain out of ApplicationManager's table, so another can be created under
/// its app ID, and goes on in a work item, which stops the registered objects, the <see cref="NativeHost"/> among them,
/// and unloads the AppDomain once they are done. Nothing that serves a request looks at whether a shutdown has begun. So
/// this takes the work item's place, and runs ASP.NET's own when the AppDomain is to go. An application may look, and end
/// what it does in the background once <see cref="HostingEnvironment.ShutdownReason"/> has one, not to start it again: so
/// that has none while the AppDomain is held.
/// </remarks>
sealed class UnloadHold
{

    const int Held = 1;
    const int Released = 2;

    readonly Func<ApplicationShutdownReason, bool> holdOff;
    readonly Func<string> name;
    readonly WaitCallback unload;
    readonly object runtime;
    readonly FieldInfo shutdownReason;
    ApplicationShutdownReason reason;
    int state;

    /// <param name="holdOff">
    /// Asked once ASP.NET has decided to unload the AppDomain, for the reason given, unless <see cref="Release"/> came
    /// first: whether to hold it off, until <see cref="Release"/>.
    /// </param>
    /// <param name="name">The AppDomain as the log names it, which it does by the host's token too once it has one.</param>
    public UnloadHold(Func<ApplicationShutdownReason, bool> holdOff, Func<string> name)
    {
        this.holdOff = holdOff;
        this.name = name;
        runtime = Internals.Field(typeof(HttpRuntime), "_theRuntime").GetValue(null);
        shutdownReason = Internals.Field(typeof(HttpRuntime), "_shutdownReason");

        var environment = Internals.Field(typeof(HostingEnvironment), "_theHostingEnvironment").GetValue(null);
        var callback = Internals.Field(typeof(HostingEnvironment), "_initiateShutdownWorkItemCallback");
        unload = (WaitCallback)callback.GetValue(environment);
        callback.SetValue(environment, new WaitCallback(OnUnload));
    }

    /// <summary>
    /// Has the unloading go on if it was held off, on another thread, and from now on holds none off. Until ASP.NET has
    /// decided on one, it starts none.
    /// </summary>
    public void Release()
    {
        if (Interlocked.Exchange(ref state, Released) == Held)
            ThreadPool.QueueUserWorkItem(Unload);
    }

    void OnUnload(object? context)
    {
        reason = (ApplicationShutdownReason)shutdownReason.GetValue(runtime);
        shutdownReason.SetValue(runtime, ApplicationShutdownReason.None);

        // released meanwhile, it goes on from here
        if (Volatile.Read(ref state) != Released && HoldOff() && Interlocked.CompareExchange(ref state, Held, 0) == 0)
            return;

        Unload(context);
    }

    void Unload(object? context)
    {
        shutdownReason.SetValue(runtime, reason);
        unload(context);
    }

    bool HoldOff()
    {
        try
        {
            return holdOff(reason);
        }
        catch (Exception e)
        {
            // this is ASP.NET's work item, on the thread pool, which an exception would end the process from: the message
            // is built inside the guard
            try
            {
                HostCallbacks.Log(HostCallbacks.Error, LogEvents.HoldOffFailed, HostCallbacks.Token, $"Holding off the unloading of {name()} failed, so it unloads.", e);
            }
            catch
            {

            }

            return false;
        }
    }

}
