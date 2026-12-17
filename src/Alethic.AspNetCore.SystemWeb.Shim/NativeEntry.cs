using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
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
    delegate int CreateHostEntry(IntPtr physicalPath, IntPtr virtualPath, IntPtr hostTable);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void StopHostEntry(long token);

    const int E_FAIL = unchecked((int)0x80004005);

    static NativeBridgeTable* bridge;
    static CreateHostEntry? createHost;
    static StopHostEntry? stopHost;
    static int generation;
    static readonly object createLock = new object();
    static readonly ConcurrentDictionary<long, string> appIds = new ConcurrentDictionary<long, string>();
    static readonly string appIdPrefix = "SystemWeb-" + Guid.NewGuid().ToString("N").Substring(0, 8) + "-";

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
            var self = typeof(NativeEntry).Assembly;
            var identity = self.GetName();
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) => Matches(e.Name, identity) ? self : null;

            bridge = (NativeBridgeTable*)new IntPtr(long.Parse(argument, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            HostCallbacks.Initialize(bridge);

            createHost = CreateHost;
            stopHost = StopHost;
            bridge->CreateHost = Marshal.GetFunctionPointerForDelegate(createHost);
            bridge->StopHost = Marshal.GetFunctionPointerForDelegate(stopHost);

            HostCallbacks.Log(HostCallbacks.Information, $".NET Framework {Environment.Version} ready in the default AppDomain");
            return 0;
        }
        catch (Exception e)
        {
            HostCallbacks.Log(HostCallbacks.Error, "Bootstrap failed: " + e);
            return Marshal.GetHRForException(e);
        }
    }

    /// <summary>
    /// Whether a requested assembly name is this assembly: the same simple name, and the same version and public key
    /// token where the request gives them. Another version of this library in the same process resolves its own.
    /// </summary>
    static bool Matches(string requested, AssemblyName identity)
    {
        try
        {
            var name = new AssemblyName(requested);
            if (!string.Equals(name.Name, identity.Name, StringComparison.OrdinalIgnoreCase))
                return false;
            if (name.Version != null && name.Version != identity.Version)
                return false;

            var token = name.GetPublicKeyToken();
            return token == null || token.SequenceEqual(identity.GetPublicKeyToken() ?? Array.Empty<byte>());
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Creates an ASP.NET AppDomain for an application, with a new app ID each time, so a new AppDomain can start
    /// while an old one for the same application drains. Its host fills in the host table. Returns 0; 1 if ASP.NET
    /// could not initialize the application, in an AppDomain that is kept all the same; or a failing HRESULT, once
    /// whatever the attempt created has started to unload.
    /// </summary>
    static int CreateHost(IntPtr physicalPath, IntPtr virtualPath, IntPtr hostTable)
    {
        var token = 0L;
        string? appId = null;
        try
        {
            token = ((NativeHostTable*)hostTable)->Token;
            appId = appIdPrefix + Interlocked.Increment(ref generation).ToString(CultureInfo.InvariantCulture);

            // CreateObject is not safe to call concurrently: it writes the default AppDomain's data store, a plain
            // Dictionary, and two at once corrupt it for every later call in the process. Not throwOnError: with it,
            // an application that fails to initialize throws before ApplicationManager records its AppDomain, which
            // then nothing can unload; without it, ASP.NET keeps the error for the AppDomain's requests, as under IIS
            NativeHost host;
            lock (createLock)
                host = (NativeHost)ApplicationManager.GetApplicationManager().CreateObject(appId, typeof(NativeHost), Marshal.PtrToStringUni(virtualPath), Marshal.PtrToStringUni(physicalPath), true, false);

            appIds[token] = appId;
            return host.Attach((long)bridge, (long)hostTable) ? 0 : 1;
        }
        catch (Exception e)
        {
            try
            {
                HostCallbacks.Log(HostCallbacks.Error, $"Creating the ASP.NET AppDomain for {Marshal.PtrToStringUni(virtualPath)} at {Marshal.PtrToStringUni(physicalPath)} failed: {e}");
            }
            catch
            {

            }

            // what the attempt registered goes too: an AppDomain whose NativeHost could not load, because bin lacks
            // this assembly or ASP.NET failed before it added bin to the AppDomain's probing path (web.config that
            // does not parse, say), or one whose Attach failed
            if (appId != null)
            {
                appIds.TryRemove(token, out _);
                try
                {
                    ApplicationManager.GetApplicationManager().ShutdownApplication(appId);
                }
                catch (Exception f)
                {
                    try
                    {
                        HostCallbacks.Log(HostCallbacks.Error, "Unloading the ASP.NET AppDomain that failed to start failed: " + f);
                    }
                    catch
                    {

                    }
                }
            }

            // never a success code: the host takes 0 and 1 for an AppDomain it can call
            return e.HResult < 0 ? e.HResult : E_FAIL;
        }
    }

    /// <summary>
    /// Starts unloading one ASP.NET AppDomain. ASP.NET lets its requests finish first; the host hears
    /// <see cref="NativeBridgeTable.HostUnloaded"/> when it goes.
    /// </summary>
    static void StopHost(long token)
    {
        try
        {
            if (appIds.TryRemove(token, out var appId))
                ApplicationManager.GetApplicationManager().ShutdownApplication(appId);
        }
        catch (Exception e)
        {
            HostCallbacks.Log(HostCallbacks.Error, "Stopping an ASP.NET AppDomain failed: " + e);
        }
    }

}
