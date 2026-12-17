using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web;
using System.Web.Hosting;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Lives in an ASP.NET AppDomain and publishes native entry points into it. A function pointer made from a delegate
/// belongs to the AppDomain the delegate was made in, so the host calling these lands straight in this AppDomain.
/// </summary>
/// <remarks>
/// A call through one of these after the AppDomain unloads would bring the process down. So when ASP.NET starts to
/// unload the AppDomain, <see cref="IRegisteredObject.Stop"/> tells the host, which makes no new calls; and the
/// AppDomain is released (unregistered) only once the calls already under way have returned. ASP.NET stops only
/// registered objects, and this one registers only once <see cref="Attach"/> has wired it to the host.
/// </remarks>
public sealed unsafe class NativeHost : MarshalByRefObject, IRegisteredObject
{

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int ProcessRequestEntry(IntPtr request, int length, long id);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void ReleaseEntry();

    // the delegates behind the published pointers live as long as the AppDomain: see InitializeLifetimeService
    ProcessRequestEntry? processRequest;
    ReleaseEntry? release;

    long token;
    volatile bool stopping;
    int unregistered;

    /// <summary>
    /// Created in the ASP.NET AppDomain by <see cref="ApplicationManager.CreateObject(string, Type, string, string, bool, bool)"/>.
    /// Not registered with ASP.NET here: until <see cref="Attach"/> has run, this AppDomain has no callbacks into the
    /// host, so a <see cref="IRegisteredObject.Stop"/> could not tell the host it is going.
    /// </summary>
    public NativeHost()
    {

    }

    /// <summary>
    /// No lease, so the remoting identity this object got when it was handed to the default AppDomain keeps it alive
    /// until the AppDomain unloads, and with it the delegates behind the published pointers. That matters after
    /// <see cref="Unregister"/>: the object is then in none of HostingEnvironment's tables, and the host may still call
    /// <see cref="Release"/>. The default AppDomain keeps no proxy; it uses one only to call <see cref="Attach"/>.
    /// </summary>
    public override object? InitializeLifetimeService() => null;

    /// <summary>
    /// Publishes this AppDomain's entry points into the host table. Called once, from the default AppDomain, right
    /// after the AppDomain is created. Returns whether ASP.NET initialized the application; if it did not, ASP.NET
    /// answers the AppDomain's requests with the error until it unloads the AppDomain itself. Registers with ASP.NET
    /// last, so that a <see cref="IRegisteredObject.Stop"/> always finds the host's callbacks wired, and stops at once
    /// if ASP.NET has started to unload the AppDomain already.
    /// </summary>
    public bool Attach(long bridgeAddress, long hostTableAddress)
    {
        var table = (NativeHostTable*)hostTableAddress;
        token = table->Token;
        HostCallbacks.Initialize((NativeBridgeTable*)bridgeAddress);

        processRequest = ProcessRequest;
        release = Release;
        table->ProcessRequest = Marshal.GetFunctionPointerForDelegate(processRequest);
        table->Release = Marshal.GetFunctionPointerForDelegate(release);

        // the last thing this AppDomain says: after this the host may free what it keeps for it
        var unloadedToken = token;
        AppDomain.CurrentDomain.DomainUnload += (s, e) =>
        {
            try
            {
                HostCallbacks.HostUnloaded(unloadedToken);
            }
            catch
            {

            }
        };

        HostCallbacks.Log(HostCallbacks.Information, $"ASP.NET AppDomain {HttpRuntime.AppDomainId} up for {HttpRuntime.AppDomainAppVirtualPath} (host {token})");

        // a configuration error, App_Code that doesn't compile, a start-up method that throws. What comes of it the host
        // says: only it knows whether the start or a request asked for this AppDomain
        var error = HostingEnvironment.InitializationException;
        if (error != null)
            HostCallbacks.Log(HostCallbacks.Error, $"ASP.NET could not initialize the application in AppDomain {HttpRuntime.AppDomainId} (host {token}): {error}");

        // last, so that ASP.NET stops this object only with its callbacks wired
        HostingEnvironment.RegisterObject(this);

        // a shutdown that started earlier may have stopped the registered objects before this one was among them, and
        // would then wait out its timeout for it: stop now, which retires the slot before the host has it
        if (HostingEnvironment.ShutdownReason != ApplicationShutdownReason.None)
            ((IRegisteredObject)this).Stop(false);

        return error == null;
    }

    int ProcessRequest(IntPtr request, int length, long id)
    {
        try
        {
            // ShutdownReason is set as soon as ASP.NET decides to unload, before it stops registered objects
            if (stopping || HostingEnvironment.ShutdownReason != ApplicationShutdownReason.None)
                return 0;

            HttpRuntime.ProcessRequest(new SystemWebWorkerRequest(NativeRequestReader.Read((byte*)request, length), new NativeResponseSink(id)));
            return 1;
        }
        catch (Exception e)
        {
            // nothing may escape into native code
            HostCallbacks.Log(HostCallbacks.Error, "Processing a request failed: " + e);
            return -1;
        }
    }

    void IRegisteredObject.Stop(bool immediate)
    {
        stopping = true;
        HostCallbacks.Log(HostCallbacks.Information, $"ASP.NET AppDomain {HttpRuntime.AppDomainId} unloading (host {token}): {HostingEnvironment.ShutdownReason}{(immediate ? ", immediately" : "")}");

        // the host makes no new calls from here on, and says how many are still running
        int active;
        try
        {
            active = HostCallbacks.HostStopping(token);
        }
        catch
        {
            active = 0;
        }

        // with calls still running, the host calls Release when the last one returns; unless ASP.NET has run out of
        // patience, which is what immediate means
        if (active == 0 || immediate)
            Unregister();
    }

    void Release()
    {
        try
        {
            Unregister();
        }
        catch (Exception e)
        {
            HostCallbacks.Log(HostCallbacks.Error, "Releasing the AppDomain failed: " + e);
        }
    }

    void Unregister()
    {
        if (Interlocked.Exchange(ref unregistered, 1) == 0)
            HostingEnvironment.UnregisterObject(this);
    }

}
