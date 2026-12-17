using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Remoting;
using System.Web.Hosting;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Runs in the .NET Framework default AppDomain. The host calls <see cref="Bootstrap"/> once; from then on it calls
/// the entry points it publishes.
/// </summary>
public static unsafe class NativeEntry
{

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int CreateHostEntry(IntPtr physicalPath, IntPtr virtualPath, IntPtr appId, IntPtr hostTable);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void StopHostEntry(long token);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int StartIntegratedEntry(IntPtr physicalPath, IntPtr virtualPath, IntPtr appId, IntPtr hostTable);

    const int E_FAIL = unchecked((int)0x80004005);

    static NativeBridgeTable* bridge;
    static CreateHostEntry? createHost;
    static StopHostEntry? stopHost;
    static StartIntegratedEntry? startIntegrated;
    static readonly object createLock = new object();

    // each AppDomain's NativeHost, by its host's token, for StopHost; it takes no lease, so a proxy works as long as the
    // AppDomain lives
    static readonly ConcurrentDictionary<long, NativeHost> hosts = new ConcurrentDictionary<long, NativeHost>();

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
            HostCallbacks.Initialize(bridge);

            createHost = CreateHost;
            stopHost = StopHost;
            bridge->CreateHost = Marshal.GetFunctionPointerForDelegate(createHost);
            bridge->StopHost = Marshal.GetFunctionPointerForDelegate(stopHost);
            startIntegrated = StartIntegrated;
            bridge->StartIntegrated = Marshal.GetFunctionPointerForDelegate(startIntegrated);

            HostCallbacks.Log(HostCallbacks.Information, $".NET Framework {Environment.Version} ready in the default AppDomain, from {typeof(NativeEntry).Assembly.Location}");
            return 0;
        }
        catch (Exception e)
        {
            HostCallbacks.TryLog(HostCallbacks.Error, "Bootstrap failed: ", e);
            return Marshal.GetHRForException(e);
        }
    }

    /// <summary>
    /// Creates an ASP.NET AppDomain for an application, under the application's app ID, and its <see cref="NativeHost"/>,
    /// which fills in the host table. ASP.NET creates an AppDomain only around an object of a type the AppDomain finds by
    /// name, in the GAC or in the site's bin, which this assembly is in neither: so it creates it around an
    /// <see cref="ISAPIRuntime"/>, as IIS does, and the <see cref="NativeHost"/> is then created in it from the file this
    /// assembly was loaded from. Returns one of the codes <see cref="NativeBridgeTable.CreateHost"/> lists, or a failing
    /// HRESULT, once whatever the attempt created has started to unload.
    /// </summary>
    static int CreateHost(IntPtr physicalPath, IntPtr virtualPath, IntPtr appId, IntPtr hostTable)
    {
        try
        {
            var token = ((NativeHostTable*)hostTable)->Token;
            var id = Marshal.PtrToStringUni(appId);
            var manager = ApplicationManager.GetApplicationManager();

            // first without the lock, which other applications' creations hold, as the host asks again every few
            // milliseconds while an AppDomain stays registered; then again, and CreateObject, under it: no AppDomain is
            // then registered under the ID but the one CreateObject creates, and only this application creates under it
            if (Registered(manager, id) == null)
            {
                ForgetUnloaded();
                lock (createLock)
                    if (Registered(manager, id) == null)
                        return Create(manager, id, Marshal.PtrToStringUni(virtualPath), Marshal.PtrToStringUni(physicalPath), token, hostTable);
            }

            // An AppDomain is still registered under the ID. The host asks for one only when it has none, or ASP.NET has
            // stopped its last, which ASP.NET does only once that has left the table: so this is one ASP.NET has not
            // stopped, one a host before this one left, say, which ASP.NET keeps in the table while it waits out file
            // changes (httpRuntime's waitChangeNotification); or one let go as it was created, as its shutdown began on
            // the thread creating it, which stays in the table until it unloads. Created now, the new object would land
            // in it, as with its ISAPIRuntime gone nothing tells CreateObject it is there. So it is told to go, should
            // ASP.NET not have decided to unload it at all, and the host tries again in a moment
            try
            {
                manager.ShutdownApplication(id);
            }
            catch (AppDomainUnloadedException)
            {
                // gone since
            }

            return NativeBridgeTable.StillRegistered;
        }
        catch (Exception e)
        {
            // the message built inside the guard too, out of memory included: nothing may escape into native code
            try
            {
                HostCallbacks.Log(HostCallbacks.Error, $"Creating the ASP.NET AppDomain for {Marshal.PtrToStringUni(virtualPath)} at {Marshal.PtrToStringUni(physicalPath)} failed: {e}");
            }
            catch
            {

            }

            // never one of the codes: the host takes those for an AppDomain it can call, or none yet
            return e.HResult < 0 ? e.HResult : E_FAIL;
        }
    }

    /// <summary>
    /// Starts an application in this AppDomain, which is the host's own, and fills in the host table: see
    /// <see cref="IntegratedApplication"/>. Returns one of the codes <see cref="NativeBridgeTable.StartIntegrated"/> lists,
    /// or a failing HRESULT.
    /// </summary>
    static int StartIntegrated(IntPtr physicalPath, IntPtr virtualPath, IntPtr appId, IntPtr hostTable)
    {
        try
        {
            var result = IntegratedApplication.Start(Marshal.PtrToStringUni(appId), Marshal.PtrToStringUni(virtualPath), Marshal.PtrToStringUni(physicalPath), (IntPtr)bridge, hostTable, out var host);
            hosts[((NativeHostTable*)hostTable)->Token] = host;
            return result;
        }
        catch (Exception e)
        {
            // as in CreateHost
            try
            {
                HostCallbacks.Log(HostCallbacks.Error, $"Starting the ASP.NET application for {Marshal.PtrToStringUni(virtualPath)} at {Marshal.PtrToStringUni(physicalPath)} in the host's AppDomain failed: {e}");
            }
            catch
            {

            }

            return e.HResult < 0 ? e.HResult : E_FAIL;
        }
    }

    /// <summary>
    /// The part of <see cref="CreateHost"/> under the create lock, once no AppDomain is registered under the app ID.
    /// What it creates and then fails with starts to unload before the exception goes on.
    /// </summary>
    static int Create(ApplicationManager manager, string id, string virtualPath, string physicalPath, long token, IntPtr hostTable)
    {
        ISAPIRuntime? runtime = null;
        try
        {
            // CreateObject is not safe to call concurrently: it writes the default AppDomain's data store, a plain
            // Dictionary, and two at once corrupt it for every later call in the process. Not throwOnError: with it, an
            // application that fails to initialize throws before ApplicationManager records its AppDomain, which then
            // nothing can unload; without it, ASP.NET keeps the error for the AppDomain's requests, as under IIS
            runtime = (ISAPIRuntime)manager.CreateObject(id, typeof(ISAPIRuntime), virtualPath, physicalPath, true, false);

            // out of the table already if ASP.NET began to unload it while it was created, a change to bin say: let go
            // before this assembly is even loaded into it
            var domain = Registered(manager, id);
            if (domain == null)
                return LetGo(runtime, virtualPath, physicalPath);

            NativeHost host;
            try
            {
                host = (NativeHost)domain.CreateInstanceFromAndUnwrap(typeof(NativeEntry).Assembly.Location, typeof(NativeHost).FullName);
            }
            catch (AppDomainUnloadedException)
            {
                // unloaded since, which it began to as it was created
                return LetGo(runtime, virtualPath, physicalPath);
            }

            // Still in the table, but going all the same if its shutdown began on this thread, inside CreateObject:
            // start-up code that HostingEnvironment.Initialize ran, a PreApplicationStartMethod or AppInitialize that
            // called HttpRuntime.UnloadAppDomain() say. ASP.NET then took it out of the table before CreateObject put it
            // there, where it stays until it unloads. The AppDomain itself knows
            if (HasLeft(host))
                return LetGo(runtime, virtualPath, physicalPath);

            var result = host.Attach((long)bridge, (long)hostTable, true);
            hosts[token] = host;

            // Attach stops the NativeHost at once if the AppDomain has begun to leave the table since, as ASP.NET's pass
            // over the registered objects may have come before the NativeHost was among them. Should it not have been able
            // to tell, the table tells too: out of it by now, the NativeHost stops here
            if (Registered(manager, id) == null)
            {
                try
                {
                    host.StopNow();
                }
                catch (AppDomainUnloadedException)
                {
                    // gone already, which the host has heard
                }
            }

            // only now that the NativeHost is registered: the AppDomain keeps a registered object, where the ISAPIRuntime
            // gone first would have left it none, and ASP.NET unloads an AppDomain once its last one goes
            Release(runtime);
            return result;
        }
        catch
        {
            // what the attempt registered goes too: an AppDomain the NativeHost could not load into, as in partial trust,
            // or one whose Attach failed
            Unload(manager, id, runtime);
            throw;
        }
    }

    /// <summary>
    /// Starts unloading the AppDomain of one host, or ending the integrated application: from inside it, as its app ID may by now name its replacement too.
    /// ASP.NET lets its requests finish first; the host hears <see cref="NativeBridgeTable.HostUnloaded"/> when it goes.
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
            HostCallbacks.TryLog(HostCallbacks.Error, "Stopping an ASP.NET AppDomain failed: ", e);
        }
    }

    /// <summary>
    /// The AppDomain registered under an app ID, or <c>null</c>: also for one that has unloaded without leaving the
    /// table, which <c>CreateObject</c> replaces.
    /// </summary>
    static AppDomain? Registered(ApplicationManager manager, string id)
    {
        try
        {
            return manager.GetAppDomain(id);
        }
        catch (AppDomainUnloadedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lets go of an AppDomain that ASP.NET began to unload while it was created, before its <see cref="NativeHost"/>
    /// attached: it goes once it has no registered objects, and the host may try again with a new one, which waits for
    /// this one to unload should it still be in ApplicationManager's table. Throws nothing.
    /// </summary>
    static int LetGo(ISAPIRuntime runtime, string virtualPath, string physicalPath)
    {
        Release(runtime);
        try
        {
            HostCallbacks.Log(HostCallbacks.Information, $"The ASP.NET AppDomain for {virtualPath} at {physicalPath} began to unload while it was created, and was let go.");
        }
        catch
        {
            // let go all the same: not a failed attempt
        }

        return NativeBridgeTable.Abandoned;
    }

    /// <summary>
    /// Whether the AppDomain a <see cref="NativeHost"/> is in has begun to leave ApplicationManager's table, by its own
    /// record, or has unloaded since.
    /// </summary>
    static bool HasLeft(NativeHost host)
    {
        try
        {
            return host.HasLeftTable();
        }
        catch (AppDomainUnloadedException)
        {
            return true;
        }
    }

    /// <summary>
    /// Unregisters the <see cref="ISAPIRuntime"/> ASP.NET created an AppDomain around, which has done its part. Its
    /// <see cref="IRegisteredObject.Stop"/> calls <c>AppDomainRestart</c> in <c>webengine4.dll</c>, which is meant for
    /// IIS, so it goes before ASP.NET would stop it. Unregistering an AppDomain's last registered object starts its
    /// unloading. Throws nothing.
    /// </summary>
    static void Release(ISAPIRuntime runtime)
    {
        try
        {
            runtime.StopProcessing();
        }
        catch (Exception e)
        {
            // its AppDomain unloaded since, say; ASP.NET stops a registered ISAPIRuntime with the other objects
            HostCallbacks.TryLog(HostCallbacks.Warning, "Unregistering the ISAPIRuntime of an ASP.NET AppDomain failed: ", e);
        }
    }

    /// <summary>
    /// Starts unloading what a failed attempt created under <paramref name="id"/>: nothing else is registered under it.
    /// Throws nothing.
    /// </summary>
    static void Unload(ApplicationManager manager, string id, ISAPIRuntime? runtime)
    {
        if (runtime != null)
            Release(runtime);

        try
        {
            manager.ShutdownApplication(id);
        }
        catch (Exception e)
        {
            HostCallbacks.TryLog(HostCallbacks.Error, "Unloading the ASP.NET AppDomain that failed to start failed: ", e);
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
