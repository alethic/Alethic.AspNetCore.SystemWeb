using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Remoting;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Shim.Hosting;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Runs in the .NET Framework default AppDomain. The host calls <see cref="Bootstrap"/> once; from then on it calls
/// the entry points it publishes.
/// </summary>
public static unsafe class NativeEntry
{

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int CreateHostEntry(HostingMode mode, IntPtr physicalPath, IntPtr virtualPath, IntPtr appId, IntPtr hostTable);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void StopHostEntry(long token);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void ThreadWaitsEntry(int change);

    const int E_FAIL = unchecked((int)0x80004005);

    static NativeBridgeTable* bridge;
    static CreateHostEntry? createHost;
    static StopHostEntry? stopHost;
    static ThreadWaitsEntry? threadWaits;

    // each AppDomain's NativeHost, by its host's token, for StopHost; it takes no lease, so a proxy works as long as the
    // AppDomain lives
    static readonly ConcurrentDictionary<long, NativeHost> hosts = new ConcurrentDictionary<long, NativeHost>();

    // ThreadWaits' failures, which would come with every wait for a client
    static readonly OncePerMinute limitsFailures = new OncePerMinute();

    /// <summary>
    /// Wires up the bridge. A .NET 10 host calls it through <c>ICLRRuntimeHost::ExecuteInDefaultAppDomain</c>, which
    /// allows only <c>static int (string)</c>; a .NET Framework host calls it directly.
    /// </summary>
    /// <param name="argument">The address of the bridge table, in hexadecimal.</param>
    /// <returns>0, or the HRESULT of what went wrong.</returns>
    public static int Bootstrap(string argument)
    {
        try
        {
            // the host loads this assembly by path; let name lookups, remoting's among them, find it too
            OwnAssembly.ResolveByName();

            bridge = (NativeBridgeTable*)new IntPtr(long.Parse(argument, NumberStyles.HexNumber, CultureInfo.InvariantCulture));

            // first, as HostCallbacks reads it too
            threadWaits = ThreadWaits;
            bridge->ThreadWaits = Marshal.GetFunctionPointerForDelegate(threadWaits);
            HostCallbacks.Initialize(bridge);

            createHost = CreateHost;
            stopHost = StopHost;
            bridge->CreateHost = Marshal.GetFunctionPointerForDelegate(createHost);
            bridge->StopHost = Marshal.GetFunctionPointerForDelegate(stopHost);

            HostCallbacks.Log(HostCallbacks.Information, LogEvents.Ready, 0, $".NET Framework {Environment.Version} ready in the default AppDomain, from {typeof(NativeEntry).Assembly.Location}");
            ThreadPoolProbe.Start();
            return 0;
        }
        catch (Exception e)
        {
            HostCallbacks.TryLog(HostCallbacks.Error, LogEvents.BootstrapFailed, 0, "Bootstrap failed.", e);
            return Marshal.GetHRForException(e);
        }
    }

    /// <summary>
    /// Hosts an application, under its app ID, the way <paramref name="mode"/> names: see <see cref="ApplicationHosting"/>.
    /// Its <see cref="NativeHost"/> fills in the host table. Returns one of the codes
    /// <see cref="NativeBridgeTable.CreateHost"/> lists, or a failing HRESULT, once an AppDomain the attempt created has
    /// started to unload.
    /// </summary>
    static int CreateHost(HostingMode mode, IntPtr physicalPath, IntPtr virtualPath, IntPtr appId, IntPtr hostTable)
    {
        var thread = ApplicationThread.Enter();
        try
        {
            // as NativeHost.LogCancelled says of a request
            if (thread.Cancelled != null)
            {
                try
                {
                    HostCallbacks.Log(HostCallbacks.Debug, LogEvents.PendingCancelled, ((NativeHostTable*)hostTable)->Token, $"A thread came to start the ASP.NET application for {Marshal.PtrToStringUni(virtualPath)} at {Marshal.PtrToStringUni(physicalPath)} with {thread.Cancelled} still pending from before; it was cancelled, and the start goes on as usual.");
                }
                catch
                {

                }
            }

            var context = new HostingContext((IntPtr)bridge, hostTable, Marshal.PtrToStringUni(appId), Marshal.PtrToStringUni(virtualPath), Marshal.PtrToStringUni(physicalPath));
            var result = ApplicationHosting.For(mode).Start(context);
            if (context.Host != null)
            {
                ForgetUnloaded();
                hosts[context.Token] = context.Host;
            }

            return result;
        }
        catch (Exception e)
        {
            // the message built inside the guard too, out of memory included: nothing may escape into native code, an abort by the
            // application's start-up code no more than the rest
            ApplicationThread.CancelAbort();
            try
            {
                var where = $"for {Marshal.PtrToStringUni(virtualPath)} at {Marshal.PtrToStringUni(physicalPath)}";
                var token = ((NativeHostTable*)hostTable)->Token;
                if (mode == HostingMode.Integrated)
                    HostCallbacks.Log(HostCallbacks.Error, LogEvents.StartFailed, token, $"Starting the ASP.NET application {where} in the host's AppDomain failed.", e);
                else
                    HostCallbacks.Log(HostCallbacks.Error, LogEvents.CreateFailed, token, $"Creating the ASP.NET AppDomain {where} failed.", e);
            }
            catch
            {

            }

            // never one of the codes: the host takes those for an AppDomain it can call, or none yet
            return e.HResult < 0 ? e.HResult : E_FAIL;
        }
        finally
        {
            thread.Leave();
        }
    }

    /// <summary>
    /// Starts unloading the AppDomain of one host, or ending the integrated application: from inside it, as its app ID may
    /// by now name its replacement too. ASP.NET lets its requests finish first; the host hears
    /// <see cref="NativeBridgeTable.HostUnloaded"/> when it goes.
    /// </summary>
    static void StopHost(long token)
    {
        try
        {
            if (hosts.TryRemove(token, out var host))
                host.Shutdown();
        }
        catch (AppDomainUnloadedException)
        {
            // gone already
        }
        catch (Exception e)
        {
            // the message built inside the guard, out of memory included: nothing may escape into native code
            try
            {
                HostCallbacks.Log(HostCallbacks.Error, LogEvents.StopFailed, token, $"Stopping the ASP.NET AppDomain of host {token} failed.", e);
            }
            catch
            {

            }
        }
    }

    /// <summary>
    /// One more of the thread pool's threads waits for a client, or one less: see <see cref="ThreadPoolLimits"/>. Twice for
    /// every such wait, so what fails is logged at most once a minute.
    /// </summary>
    static void ThreadWaits(int change)
    {
        try
        {
            ThreadPoolLimits.OnWaiting(change);
        }
        catch (Exception e)
        {
            // the message built inside the guard, out of memory included: nothing may escape into native code
            try
            {
                if (limitsFailures.IsDue(out var skipped))
                {
                    var again = skipped == 0 ? "" : $", as it did {skipped} more time(s) since the last line like this";
                    HostCallbacks.Log(HostCallbacks.Error, LogEvents.LimitsFailed, 0, $"Changing the .NET Framework thread pool's limits for a thread that waits for its client failed{again}.", e);
                }
            }
            catch
            {

            }
        }
    }

    /// <summary>
    /// Lets go of the NativeHosts of AppDomains that have unloaded, as one does on a recycle without StopHost: a call
    /// to an object in an unloaded AppDomain fails at once.
    /// </summary>
    static void ForgetUnloaded()
    {
        foreach (var entry in hosts)
        {
            try
            {
                entry.Value.Ping();
            }
            catch (AppDomainUnloadedException)
            {
                hosts.TryRemove(entry.Key, out _);
            }
            catch (RemotingException)
            {
                hosts.TryRemove(entry.Key, out _);
            }
            catch
            {
                // kept: StopHost can still try it
            }
        }
    }

}
