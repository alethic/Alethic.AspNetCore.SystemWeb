using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web;
using System.Web.Configuration;
using System.Web.Hosting;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Shim.Hosting;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// Lives in an ASP.NET AppDomain and publishes native entry points into it. A function pointer made from a delegate
/// belongs to the AppDomain the delegate was made in, so the host calling these lands straight in this AppDomain.
/// </summary>
/// <remarks>
/// A call through one of these after the AppDomain unloads would bring the process down. So when ASP.NET stops this
/// object, as it unloads the AppDomain, <see cref="IRegisteredObject.Stop"/> tells the host, which makes no new calls;
/// and the AppDomain is released (unregistered) only once the calls already under way have returned. ASP.NET goes on
/// without that if it takes too long, and then <see cref="LastCall"/> has it wait before it unloads the AppDomain. Until it
/// is stopped the AppDomain serves, as under IIS. ASP.NET stops only registered objects, and this one registers only once
/// <see cref="Attach"/> has wired it to the host.
/// </remarks>
public sealed unsafe class NativeHost : MarshalByRefObject, IRegisteredObject
{

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int ProcessRequestEntry(IntPtr request, int length, long id);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int IsGoingEntry();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void Entry();

    // the delegates behind the published pointers live as long as the AppDomain: see InitializeLifetimeService
    ProcessRequestEntry? processRequest;
    ProcessRequestEntry? warmUp;
    IsGoingEntry? isGoing;
    Entry? prepareNext;
    Entry? takeOver;
    Entry? release;

    UnloadHold? hold;
    LastCall? lastCall;
    bool ignoresFileChanges;
    bool cannotOverlap;
    long token;
    volatile bool stopping;
    int stopped;
    int unregistered;

    // set first as the AppDomain unloads: from then on the default AppDomain's probe queues nothing more into it
    volatile bool unloading;

    // the requests a thread abort has ended, which an application may do to each of its own
    readonly OncePerMinute aborts = new OncePerMinute();

    // this AppDomain's queue in .NET Framework's thread pool, which the default AppDomain's probe watches
    readonly PoolQueue pool = new PoolQueue();

    /// <summary>
    /// The default AppDomain creates this object here by path, from the <c>systemweb</c> folder, where an ASP.NET
    /// AppDomain never looks for an assembly by name: it looks in the GAC and in the site's bin. So before the first one
    /// exists, this AppDomain is given its own answer to a lookup by name for this assembly.
    /// </summary>
    static NativeHost()
    {
        OwnAssembly.ResolveByName();
    }

    /// <summary>
    /// Created in the ASP.NET AppDomain from the default AppDomain, once ASP.NET has created the AppDomain around an
    /// <see cref="ISAPIRuntime"/>. Not registered with ASP.NET here: until <see cref="Attach"/> has run, this AppDomain
    /// has no callbacks into the host, so a <see cref="IRegisteredObject.Stop"/> could not tell the host it is going.
    /// </summary>
    public NativeHost()
    {

    }

    /// <summary>
    /// No lease, so the remoting identity this object got when it was handed to the default AppDomain keeps it alive
    /// until the AppDomain unloads, and with it the delegates behind the published pointers. That matters after
    /// <see cref="Unregister"/>: the object is then in none of HostingEnvironment's tables, and the host may still call
    /// <see cref="Release"/>. And the default AppDomain keeps its proxy, however long the AppDomain lives, to call
    /// <see cref="Shutdown"/> when the host stops this AppDomain; it lets go then, or once it finds the AppDomain unloaded.
    /// </summary>
    public override object? InitializeLifetimeService() => null;

    /// <summary>
    /// Whether ASP.NET has begun to take this AppDomain out of ApplicationManager's table, by HostingEnvironment's own
    /// record; <c>false</c> if that cannot be read. Called from the default AppDomain before <see cref="Attach"/>, as the
    /// table cannot always tell: a shutdown that began on the thread creating the AppDomain, inside
    /// <c>HostingEnvironment.Initialize</c>, a start-up method that called <c>HttpRuntime.UnloadAppDomain()</c> say,
    /// leaves the AppDomain in the table until it unloads.
    /// </summary>
    public bool HasLeftTable() => HostingInternals.HasLeftAppManagerTable() == true;

    /// <summary>
    /// Publishes the application's values as this AppDomain's data, from the block at <paramref name="values"/>, which the
    /// host keeps for the length of the call: what came through BinaryFormatter deserialized here, where its type loads from
    /// the application's bin. All or none: throws, having published nothing, for a value it can't deserialize, or a name
    /// the AppDomain has data under already, which the start-up code that ASP.NET ran as it created the AppDomain may have
    /// set. If ASP.NET answers the AppDomain's requests in the application's place, this publishes nothing and doesn't throw:
    /// as it could not initialize the application, where a value may fail for the same reason, and ASP.NET's is the error that
    /// <see cref="Attach"/> is to report; or as the application is offline, which ASP.NET looks into if a value fails. Called
    /// before <see cref="Attach"/>, after which requests may come.
    /// </summary>
    public void PublishValues(long values, int length)
    {
        var offset = 0;
        NativeValueReader.Read((byte*)values, ref offset, length, out var names, out var read);
        if (offset != length)
            throw new InvalidOperationException($"The block of application values is {length} bytes long, but its values end at {offset}.");

        if (!NativeValueReader.Deserialize("application value", names, read))
            return;

        var domain = AppDomain.CurrentDomain;
        foreach (var name in names)
            if (domain.GetData(name) != null)
                throw new InvalidOperationException($"The application value \"{name}\" can't be given: the AppDomain has data of that name already, which the application's start-up code may have set.");

        for (var i = 0; i < names.Length; i++)
            domain.SetData(names[i], read[i]);
    }

    /// <summary>
    /// Leaves it to ASP.NET what a change to the application's files does: see <see cref="FileChanges"/>. Called before
    /// <see cref="Attach"/>, after which requests may come.
    /// </summary>
    public void HeedFileChanges() => FileChanges.Heed(mayStop: false);

    /// <summary>
    /// Has ASP.NET ignore changes to the application's files from now on, unless it has decided to unload the AppDomain
    /// already: see <see cref="FileChanges"/>. Called before <see cref="Attach"/>, after which requests may come.
    /// </summary>
    public void IgnoreFileChanges() => ignoresFileChanges = FileChanges.Ignore();

    /// <summary>
    /// Has ASP.NET ask the host before it unloads this AppDomain, from now on, as the host may have it serve until another
    /// has taken over: see <see cref="UnloadHold"/>. One beside which no other can start, see
    /// <see cref="ApplicationCode.CanOverlap"/>, unloads as ever. Called before <see cref="Attach"/>, after which requests may
    /// come.
    /// </summary>
    public void AskBeforeUnloading()
    {
        cannotOverlap = !ApplicationCode.CanOverlap;
        FileChanges.Heed(mayStop: !cannotOverlap);
        if (cannotOverlap)
            return;

        ApplicationCode.LoadBin();
        hold = new UnloadHold(IsToServeOn, () => Name);
    }

    /// <summary>
    /// Publishes this AppDomain's entry points into the host table. Called once, from the default AppDomain, right
    /// after the AppDomain is created. Returns <see cref="NativeBridgeTable.Created"/>; or, if ASP.NET could not
    /// initialize the application, <see cref="NativeBridgeTable.NotInitialized"/> or
    /// <see cref="NativeBridgeTable.HostingInitFailed"/>, and ASP.NET then answers the AppDomain's requests with the
    /// error until it unloads the AppDomain itself. Registers with ASP.NET last, so that a
    /// <see cref="IRegisteredObject.Stop"/> always finds the host's callbacks wired, and then stops at once if ASP.NET
    /// has begun to take the AppDomain out of ApplicationManager's table by then.
    /// </summary>
    /// <param name="bridgeAddress">The address of the bridge table.</param>
    /// <param name="hostTableAddress">The address of the host table.</param>
    public int Attach(long bridgeAddress, long hostTableAddress)
    {
        var table = (NativeHostTable*)hostTableAddress;
        token = table->Token;
        HostCallbacks.Initialize((NativeBridgeTable*)bridgeAddress, token);

        processRequest = ProcessRequest;
        warmUp = WarmUp;
        isGoing = IsGoing;
        prepareNext = PrepareNext;
        takeOver = TakeOver;
        release = Release;
        table->ProcessRequest = Marshal.GetFunctionPointerForDelegate(processRequest);
        table->WarmUp = Marshal.GetFunctionPointerForDelegate(warmUp);
        table->IsGoing = Marshal.GetFunctionPointerForDelegate(isGoing);
        table->PrepareNext = Marshal.GetFunctionPointerForDelegate(prepareNext);
        table->TakeOver = Marshal.GetFunctionPointerForDelegate(takeOver);
        table->Release = Marshal.GetFunctionPointerForDelegate(release);
        table->RequestQueueLimit = ReadRequestQueueLimit();

        // the last thing this AppDomain says: after this the host may free what it keeps for it. Before it, the probe's calls
        // find it unloading, and queue nothing more into it
        var unloadedToken = token;
        AppDomain.CurrentDomain.DomainUnload += (s, e) =>
        {
            try
            {
                unloading = true;
                HostCallbacks.HostUnloaded(unloadedToken);
            }
            catch
            {

            }
        };

        HostCallbacks.Log(HostCallbacks.Information, LogEvents.AppDomainUp, token, $"ASP.NET AppDomain {HttpRuntime.AppDomainId} up for {HttpRuntime.AppDomainAppVirtualPath} (host {token}){(ignoresFileChanges ? "; it ignores changes to its files" : "")}");
        if (cannotOverlap)
            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.RecyclesAsOnChange, token, $"The application in AppDomain {HttpRuntime.AppDomainId} recycles as with OnChange, not Overlapped: its web.config turns on compilation's optimizeCompilations, with which a new AppDomain would get the code of the one still serving.");

        // a configuration error, App_Code that doesn't compile, a start-up method that throws. What comes of it the host
        // says: only it knows whether the start or a request asked for this AppDomain. App_Offline.htm is no such error, though
        // ASP.NET keeps it as one, if it has looked for it by now
        var error = HostingEnvironment.InitializationException;
        if (error != null && HostingInternals.IsOffline() == true)
            error = null;

        if (error != null)
            HostCallbacks.Log(HostCallbacks.Error, LogEvents.NotInitialized, token, $"ASP.NET could not initialize the application in AppDomain {HttpRuntime.AppDomainId} (host {token}).", error);

        // from here on ASP.NET's last step waits for this object to be stopped, which it is only once it is registered
        try
        {
            lastCall = new LastCall();
        }
        catch (Exception e)
        {
            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.NoLastCall, token, $"ASP.NET may unload AppDomain {HttpRuntime.AppDomainId} (host {token}) before a request has left it that takes longer than its shutdownTimeout.", e);
        }

        // last, so that ASP.NET stops this object only with its callbacks wired
        HostingEnvironment.RegisterObject(this);

        // ASP.NET stops the registered objects once it has begun to take the AppDomain out of ApplicationManager's table.
        // Begun before this object registered, its pass may have come before this object was among them, and would then
        // wait out its shutdownTimeout for it, or have found none and ended: so it stops now. Not begun, the pass is yet
        // to come and finds it, however long ASP.NET first waits out file changes, and the AppDomain serves meanwhile.
        // Not merely because ShutdownReason is set: ASP.NET sets that before it waits
        var left = HostingInternals.HasLeftAppManagerTable();
        if (left == true)
            StopNow();
        else if (left == null)
            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.TableUnreadable, token, $"Whether ASP.NET has begun to unload AppDomain {HttpRuntime.AppDomainId} (host {token}) could not be read; only ApplicationManager's table tells.");

        if (error == null)
            return NativeBridgeTable.Created;

        // failed in HostingInit, on the configuration mostly, ASP.NET unloads the AppDomain once it has answered a request
        return HostingInternals.HostingInitFailed() == true ? NativeBridgeTable.HostingInitFailed : NativeBridgeTable.NotInitialized;
    }

    /// <summary>
    /// How many requests the application lets wait at once: <c>httpRuntime</c>'s <c>appRequestQueueLimit</c>, 5000 unless its
    /// <c>web.config</c> says otherwise.
    /// </summary>
    static int ReadRequestQueueLimit()
    {
        try
        {
            if (WebConfigurationManager.GetSection("system.web/httpRuntime") is HttpRuntimeSection section)
                return section.AppRequestQueueLimit;
        }
        catch
        {
            // a configuration ASP.NET could not read, whose error it answers the requests with
        }

        return 5000;
    }

    /// <summary>
    /// Stops this object as ASP.NET would, which retires the slot before the host has it, should ASP.NET's pass over
    /// the registered objects have come before this object was among them. <see cref="Attach"/> calls it when
    /// HostingEnvironment's record says the AppDomain has begun to leave ApplicationManager's table; the default
    /// AppDomain, right after, when the table itself no longer has it, for the case that record cannot be read. Stopped
    /// twice, by both or by ASP.NET too, it unregisters once.
    /// </summary>
    public void StopNow() => ((IRegisteredObject)this).Stop(false);

    /// <summary>
    /// Starts unloading this AppDomain, as ASP.NET does on a recycle, or has it go on if it was held off:
    /// <see cref="IRegisteredObject.Stop"/> follows, and the host hears <see cref="NativeBridgeTable.HostUnloaded"/> when it
    /// goes. Called from the default AppDomain when the host stops this AppDomain. Stopped from inside, it is this AppDomain
    /// that goes, though by now its app ID may name its replacement too.
    /// </summary>
    public void Shutdown()
    {
        try
        {
            if (hold != null)
            {
                // ASP.NET may have decided to unload it before this, and be waiting for other changes to follow: there is
                // nothing to wait for, and until it goes on no other can be created under the app ID
                FileChanges.EndWait();

                // first, so that the host, which wants it gone, isn't asked
                hold.Release();
            }

            HostingEnvironment.InitiateShutdown();
        }
        catch (Exception e)
        {
            try
            {
                HostCallbacks.Log(HostCallbacks.Error, LogEvents.ShutdownFailed, token, $"Starting to unload ASP.NET AppDomain {HttpRuntime.AppDomainId} (host {token}) failed.", e);
            }
            catch
            {

            }
        }
    }

    /// <summary>
    /// Does nothing. A call to it fails once this AppDomain has unloaded, which tells the default AppDomain it can let
    /// go of its proxy.
    /// </summary>
    public void Ping()
    {

    }

    /// <summary>
    /// Queues nothing to .NET Framework's thread pool, from this AppDomain, so into its own queue, for the default
    /// AppDomain's <see cref="ThreadPoolProbe"/> to time: returns when it did, by the Stopwatch; or -1 once the AppDomain is
    /// unloading, having queued nothing. The probe calls it by remoting, off the request path, and never while what it
    /// queued last is still to run. It neither logs nor calls the host, and takes no lock it could wait on.
    /// </summary>
    public long QueueInPool() => unloading ? -1 : pool.Queue();

    /// <summary>
    /// When what <see cref="QueueInPool"/> queued last ran, by the Stopwatch: 0 if it has not yet, or -1 once the AppDomain
    /// is unloading. The probe calls it by remoting, off the request path. It neither logs nor calls the host, and takes no
    /// lock it could wait on.
    /// </summary>
    public long RanInPool() => unloading ? -1 : pool.Ran;

    int ProcessRequest(IntPtr request, int length, long id)
    {
        var thread = ApplicationThread.Enter();
        HostRequest? host = null;
        SystemWebRequest? read = null;
        SystemWebWorkerRequest? workerRequest = null;
        try
        {
            if (thread.Cancelled != null)
                LogCancelled(thread.Cancelled);

            // Refused only once ASP.NET has stopped this object, which it does once the AppDomain has left
            // ApplicationManager's table, so the app ID is free for the next AppDomain. Until then the AppDomain serves,
            // as under IIS, which sends an AppDomain requests until ASP.NET stops its ISAPIRuntime: ASP.NET may set
            // ShutdownReason seconds before that, while it waits out file changes, or for a change it then ignores
            if (stopping)
                return 0;

            host = new HostRequest(id, token);
            read = NativeRequestReader.Read((byte*)request, length);
            workerRequest = new SystemWebWorkerRequest(read, host);
            NativeRequestReader.Take((byte*)request);
            workerRequest.Process();
            return 1;
        }
        catch (Exception e)
        {
            // nothing may escape into native code, the logging included
            ApplicationThread.CancelAbort();
            LogFailure(read, workerRequest, warmUp: false, e);
            return End((byte*)request, host);
        }
        finally
        {
            thread.Leave();
        }
    }

    /// <summary>
    /// Logs what processing a request threw, throwing nothing: for the <c>catch</c> of an entry point, as the message is
    /// built inside the guard. A thread abort that ASP.NET did not cancel ends the request it comes in, as under IIS,
    /// whoever asked for it: the request's own code, as some applications end their responses that way, or code that aborted
    /// the thread after an earlier request on it. That is a Warning, at most once a minute, without the stack, which only
    /// ever shows ASP.NET's own frames. Anything else is an Error.
    /// </summary>
    /// <param name="request">The request, once it has been read; <c>null</c> before.</param>
    /// <param name="workerRequest">What presents it to ASP.NET, once there is that.</param>
    /// <param name="warmUp">Whether the request is a warm-up request.</param>
    /// <param name="e">What the processing threw.</param>
    void LogFailure(SystemWebRequest? request, SystemWebWorkerRequest? workerRequest, bool warmUp, Exception e)
    {
        try
        {
            var what = request == null ? (warmUp ? "a warm-up request" : "a request") : warmUp ? $"the warm-up request for {request.RawUrl}" : $"the request to {request.Path}";
            if (e is not ThreadAbortException)
            {
                HostCallbacks.Log(HostCallbacks.Error, LogEvents.ProcessingFailed, token, $"Processing {what} in {Name} failed{(request == null ? " before it was read" : "")}.", e);
                return;
            }

            if (!aborts.IsDue(out var skipped))
                return;

            string outcome;
            if (request == null)
                outcome = " before it was read, and the host answers it with 500.";
            else if (workerRequest != null && workerRequest.HasEnded && workerRequest.SentStatus != 0)
                outcome = $", and ASP.NET ended the response as when a page throws, with status {workerRequest.SentStatus}.";
            else
                outcome = " before ASP.NET had ended it, and the host answers it with 500, or cuts the response short if part of it has gone out.";

            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.AbortEnded, token, $"A thread abort ended {what} in {Name}{outcome} The thread goes on to the next request.{OncePerMinute.Since(skipped)}");
        }
        catch
        {

        }
    }

    /// <summary>
    /// Says, at Debug, that the thread came in with an abort or an interrupt still pending from before the request, which
    /// <see cref="ApplicationThread.Enter"/> has cancelled. Code that aborts or interrupts threads it doesn't own leaves one,
    /// asked for during or after an earlier request on the thread; mostly an interrupt on .NET 10, where the thread waits
    /// for the next request outside the .NET Framework runtime. Nothing failed, so nothing more is said. Throws nothing.
    /// </summary>
    /// <param name="what">What was cancelled, as <see cref="ApplicationThread.Cancelled"/> names it.</param>
    void LogCancelled(string what) =>
        TryLog(HostCallbacks.Debug, LogEvents.PendingCancelled, "A thread came into {0} with {1} still pending from before this request; it was cancelled, and the request runs as usual.", null, what);

    /// <summary>
    /// What to return for a request whose processing threw: that it failed, if it never began; or that it was accepted, its end
    /// being the host's to hear, from ASP.NET if that had ended it by then.
    /// </summary>
    static int End(byte* request, HostRequest? host)
    {
        if (host == null)
            return -1;

        // which may not have been done yet
        NativeRequestReader.Take(request);
        host.Fail();
        return 1;
    }

    /// <summary>
    /// As <see cref="ProcessRequest"/>, for a request of the host's own, before any of a client's: see
    /// <see cref="WarmUpRequest"/>.
    /// </summary>
    int WarmUp(IntPtr request, int length, long id)
    {
        var thread = ApplicationThread.Enter();
        HostRequest? host = null;
        SystemWebRequest? read = null;
        WarmUpRequest? workerRequest = null;
        try
        {
            if (thread.Cancelled != null)
                LogCancelled(thread.Cancelled);

            if (stopping)
                return 0;

            host = new HostRequest(id, token);
            read = NativeRequestReader.Read((byte*)request, length);
            workerRequest = new WarmUpRequest(read, host);
            NativeRequestReader.Take((byte*)request);
            workerRequest.Process();
            return 1;
        }
        catch (Exception e)
        {
            // nothing may escape into native code, the logging included
            ApplicationThread.CancelAbort();
            LogFailure(read, workerRequest, warmUp: true, e);
            return End((byte*)request, host);
        }
        finally
        {
            thread.Leave();
        }
    }

    int IsGoing()
    {
        try
        {
            return FileChanges.IsGoing ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    void PrepareNext()
    {
        try
        {
            ApplicationCode.RenewTranslations();
        }
        catch (Exception e)
        {
            // in the AppDomain the next takes over from
            TryLog(HostCallbacks.Warning, LogEvents.TranslationsMayBeStale, "The next AppDomain after {0} may not have translations that have changed.", e);
        }
    }

    void TakeOver()
    {
        try
        {
            ApplicationCode.PutAsideReplaced();
        }
        catch (Exception e)
        {
            // in the AppDomain that takes over
            TryLog(HostCallbacks.Warning, LogEvents.AppCodeObjectsUnreadable, "Objects of App_Code's types from before a change to it may not be readable in {0}.", e);
        }
    }

    /// <summary>
    /// Whether this AppDomain, which ASP.NET has decided to unload, is to serve on, until <see cref="Shutdown"/>. The host
    /// says, as it knows whether another will take over. One that has nothing to serve it is only told of: which has had no
    /// request for as long as <c>hostingEnvironment</c>'s <c>idleTimeout</c> allows; in which ASP.NET could not initialize the
    /// application, and which answers with the error; or whose <c>Application_Start</c> asked for this itself.
    /// </summary>
    bool IsToServeOn(ApplicationShutdownReason reason)
    {
        var canServe = reason != ApplicationShutdownReason.IdleTimeout && HostingInternals.InitializationFailed() != true && HostingInternals.StartAskedToUnload() != true;

        // before another may start, which is once the host has been asked
        try
        {
            if (canServe)
                ApplicationCode.Part();
        }
        catch (Exception e)
        {
            TryLog(HostCallbacks.Warning, LogEvents.CompiledNotApart, "What ASP.NET compiles for {0}, which is to unload, is not all kept apart from the next AppDomain's.", e);
        }

        if (!HostCallbacks.HostLeaving(token, canServe))
            return false;

        // the host counts on it from here on, whatever fails below
        try
        {
            HostCallbacks.Log(HostCallbacks.Information, LogEvents.ToUnload, token, $"ASP.NET is to unload AppDomain {HttpRuntime.AppDomainId} (host {token}): {reason}; it serves until another has taken over.");

            // A change to a page has ASP.NET compile it again, which it would for the code this AppDomain has loaded: the new
            // pages of a deployment may not go with that. So those it has stay as they are here, and the other has the new. A
            // page it first needs by now it still reads as it is, as it does a folder's own web.config once nobody has asked
            // for anything in the folder for a minute
            FileChanges.StopWatching();
        }
        catch (Exception e)
        {
            TryLog(HostCallbacks.Warning, LogEvents.FilesStillWatched, "ASP.NET goes on watching the files of {0}, which is to unload.", e);
        }

        return true;
    }

    void IRegisteredObject.Stop(bool immediate)
    {
        stopping = true;

        // Said once: ASP.NET stops the object again, immediately, once its shutdownTimeout has run out, which the Warning
        // below tells of; and StopNow may come twice. A first stop that is immediate is one ASP.NET made without having let
        // the object finish first: it registered after ASP.NET's first pass over its objects, or only as the AppDomain unloads
        if (Interlocked.Exchange(ref stopped, 1) == 0)
        {
            try
            {
                HostCallbacks.Log(HostCallbacks.Information, LogEvents.Unloading, token, $"ASP.NET AppDomain {HttpRuntime.AppDomainId} unloading (host {token}): {HostingEnvironment.ShutdownReason}{(immediate ? ", immediately" : "")}");
            }
            catch
            {
                // the host hears of it below whatever the logging does
            }
        }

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
        // patience, which is what immediate means: then it goes on, up to its last step
        if (active == 0)
        {
            OnLastCallReturned();
        }
        else if (immediate)
        {
            LogShutdownTimeout(active);
            Unregister();
        }
    }

    /// <summary>
    /// Says that ASP.NET's <c>shutdownTimeout</c> has run out with calls of the host's still running in this AppDomain, and
    /// what comes of that. Throws nothing. One of the calls may be a <see cref="Release"/> already on its way, so there may
    /// be one with none running.
    /// </summary>
    void LogShutdownTimeout(int active)
    {
        try
        {
            var then = lastCall != null
                ? "It unloads once they have returned, however long that takes."
                : "Nothing holds its unloading back until they have returned, as was logged when it came up, so ASP.NET may unload it while one is still in it, which ends the process.";

            HostCallbacks.Log(HostCallbacks.Warning, LogEvents.ShutdownTimeout, token, $"ASP.NET's shutdownTimeout has run out with {active} call(s) of the host's still running in {Name}, for {HttpRuntime.AppDomainAppVirtualPath} at {HttpRuntime.AppDomainAppPath}. {then}");
        }
        catch
        {

        }
    }

    void Release()
    {
        try
        {
            OnLastCallReturned();
        }
        catch (Exception e)
        {
            // nothing may escape into native code, the logging included
            TryLog(HostCallbacks.Error, LogEvents.ReleaseFailed, "Letting {0} unload, as the host's last call into it has returned, failed.", e);
        }
    }

    void OnLastCallReturned()
    {
        ApplicationCode.Discard();
        lastCall?.Returned();
        Unregister();
    }

    void Unregister()
    {
        if (Interlocked.Exchange(ref unregistered, 1) == 0)
            HostingEnvironment.UnregisterObject(this);
    }

    /// <summary>
    /// This AppDomain as the log names it, with the host's token once it has one, which ties its lines to the host's. The
    /// default AppDomain's <see cref="ThreadPoolProbe"/> reads it once, by remoting, for its own lines about this AppDomain.
    /// </summary>
    public string Name => token == 0 ? $"ASP.NET AppDomain {HttpRuntime.AppDomainId}" : $"ASP.NET AppDomain {HttpRuntime.AppDomainId} (host {token})";

    /// <summary>
    /// Logs <paramref name="format"/>, with this AppDomain's <see cref="Name"/> for its <c>{0}</c> and
    /// <paramref name="argument"/> for its <c>{1}</c>, and <paramref name="exception"/> as its exception, throwing nothing: for
    /// a <c>catch</c> in an entry point or a callback, as the message is built inside the guard. Callers pass a literal and
    /// references, which allocate nothing.
    /// </summary>
    void TryLog(int level, int eventId, string format, Exception? exception, string? argument = null)
    {
        try
        {
            HostCallbacks.Log(level, eventId, token, string.Format(CultureInfo.InvariantCulture, format, Name, argument), exception);
        }
        catch
        {

        }
    }

}
