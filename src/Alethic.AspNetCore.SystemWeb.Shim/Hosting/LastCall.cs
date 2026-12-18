using System;
using System.Threading;
using System.Web;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// Has ASP.NET unload this AppDomain only once the host's last call into it has returned.
/// </summary>
/// <remarks>
/// ASP.NET waits for a registered object, as the <see cref="NativeHost"/> is while calls are in the AppDomain, no longer
/// than <c>hostingEnvironment</c>'s <c>shutdownTimeout</c>. From then on it goes by its own count of the requests, which it
/// waits for as long as they take, and unloads the AppDomain a quarter of a second after the last has ended. The thread
/// that brought that request may still be in the AppDomain by then, or the host about to call <c>Release</c> in it, and
/// either would end the process. So this takes the place of ASP.NET's last step, the work item that waits for the
/// requests, ends the application and unloads the AppDomain, and runs that once the last call has returned.
/// </remarks>
sealed class LastCall
{

    readonly ManualResetEvent returned = new ManualResetEvent(false);
    readonly WaitCallback unload;

    /// <summary>
    /// Puts itself in place of ASP.NET's last step, which then comes only after <see cref="Returned"/>.
    /// </summary>
    public LastCall()
    {
        var runtime = Internals.Field(typeof(HttpRuntime), "_theRuntime").GetValue(null);
        var callback = Internals.Field(typeof(HttpRuntime), "_appDomainUnloadallback");
        unload = (WaitCallback)callback.GetValue(runtime) ?? throw new InvalidOperationException("ASP.NET has nothing to unload the AppDomain with.");
        callback.SetValue(runtime, new WaitCallback(Unload));
    }

    /// <summary>
    /// The host's last call has returned, or is about to, and none will come.
    /// </summary>
    public void Returned() => returned.Set();

    void Unload(object? state)
    {
        returned.WaitOne();
        unload(state);
    }

}
