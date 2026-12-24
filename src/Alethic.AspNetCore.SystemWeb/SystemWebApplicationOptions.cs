using System;
using System.Collections.Generic;
using System.Diagnostics;

using Microsoft.AspNetCore.Http;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// Options for one classic ASP.NET application mapped onto the pipeline.
/// </summary>
public sealed class SystemWebApplicationOptions
{

    // the stacks of many more would take the address space of a 32-bit process
    int maxConcurrentThreads = Math.Min(100 * ProcessorCount, IntPtr.Size == 4 ? 500 : int.MaxValue);
    SystemWebThreads threads = SystemWebThreads.Dedicated;
    int minPoolThreads;

    /// <summary>
    /// How many processors the process may run on, which ASP.NET counts too. On .NET Framework, <see cref="Environment"/> counts
    /// all the computer's.
    /// </summary>
    internal static int ProcessorCount
    {
        get
        {
#if !NET
            try
            {
                using var process = Process.GetCurrentProcess();
                var mask = process.ProcessorAffinity;
                var bits = IntPtr.Size == 4 ? (uint)mask.ToInt32() : (ulong)mask.ToInt64();
                var count = 0;
                for (; bits != 0; bits &= bits - 1)
                    count++;

                if (count > 0)
                    return Math.Min(count, Environment.ProcessorCount);
            }
            catch
            {
                // as many as there are, then
            }
#endif
            return Environment.ProcessorCount;
        }
    }

    /// <summary>
    /// The application's folder: where its <c>web.config</c> and <c>bin</c> folder are. A relative path is resolved
    /// against the process's current directory, not the content root, and a Windows service's is <c>System32</c>: pass
    /// an absolute path, such as <c>Path.Combine(AppContext.BaseDirectory, "site")</c>.
    /// </summary>
    public string PhysicalPath { get; set; } = "";

    /// <summary>
    /// Documents served for a request to a folder, in order of preference. IIS does this from
    /// <c>system.webServer/defaultDocument</c>, which nothing reads here.
    /// </summary>
    public IList<string> DefaultDocuments { get; } = new List<string>() { "Default.aspx", "Default.htm", "index.htm", "index.html" };

    /// <summary>
    /// Path segments never served, at any depth. IIS hides these through request filtering; the classic pipeline
    /// on its own would serve, for one, the assemblies in <c>bin</c>.
    /// </summary>
    public IList<string> HiddenSegments { get; } = new List<string>() { "bin", "App_Code", "App_GlobalResources", "App_LocalResources", "App_WebReferences", "App_Data", "App_Browsers" };

    /// <summary>
    /// Whether to create the application's first AppDomain when the pipeline is built, rather than on the first
    /// request; an application ASP.NET cannot initialize then fails the mapping, as does one whose new AppDomains begin to
    /// unload as they are created, three in a row. One whose last AppDomain, an earlier host's in the process say, is
    /// still registered with ASP.NET after 10 seconds starts without one. What creates the next, after ASP.NET unloads
    /// one (a <c>web.config</c> or <c>bin</c> change, say), is <see cref="Recycling"/>'s to say, whatever this is set
    /// to. Creating an AppDomain runs the application's <c>PreApplicationStartMethod</c> and
    /// <c>AppInitialize</c> code; ASP.NET raises <c>Application_Start</c> on an AppDomain's first request either way.
    /// Defaults to <c>true</c>.
    /// </summary>
    public bool StartImmediately { get; set; } = true;

    /// <summary>
    /// What a change to the application's files does to the AppDomain it runs in: has ASP.NET recycle it, as under IIS, or
    /// once another has taken over, or nothing until the process restarts. Defaults to
    /// <see cref="SystemWebRecycling.OnChange"/>.
    /// </summary>
    public SystemWebRecycling Recycling { get; set; } = SystemWebRecycling.OnChange;

    /// <summary>
    /// What a new AppDomain is asked for, in order, before it takes over, with
    /// <see cref="SystemWebRecycling.Overlapped"/>: it does once it has answered each without an error. One is any status of
    /// 500 or above, and what would be one but for the application's <c>customErrors</c> or <c>Application_Error</c>; a 404
    /// is one if it is for something the page needs, a control say, rather than for the page itself or of the application's
    /// own making. Each is a path within the application, its root being <c>/</c>, which is requested from <c>localhost</c>;
    /// or a whole URL of the application's, at its own root, such as <c>https://www.example.com/start.aspx</c>. An
    /// application that goes by its host name, or wants HTTPS, needs that instead of the default, which <c>Clear</c> takes
    /// out. These requests come straight from the host, not through the server or any middleware, with the User-Agent
    /// <c>Mozilla/5.0 (compatible; Alethic.AspNetCore.SystemWeb-WarmUp)</c>, and ASP.NET's output cache keeps no answer to
    /// them. Without any, a new AppDomain takes over before its <c>Application_Start</c> has run, which its first request
    /// then waits for. Defaults to <c>/</c>.
    /// </summary>
    public IList<string> WarmUpUrls { get; } = new List<string>() { "/" };

    /// <summary>
    /// Which threads run the application's requests in ASP.NET: dedicated threads, or the host's thread pool. See
    /// <see cref="SystemWebThreads"/>. Defaults to <see cref="SystemWebThreads.Dedicated"/>.
    /// </summary>
    public SystemWebThreads Threads
    {
        get => threads;
        set => threads = value is SystemWebThreads.Dedicated or SystemWebThreads.ThreadPool ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Not a way to run an application's requests.");
    }

    /// <summary>
    /// The most threads the application's requests run on at once, within an AppDomain: dedicated ones, or with
    /// <see cref="SystemWebThreads.ThreadPool"/> the pool's. A request holds one while its page's code runs or waits, for a
    /// database say, until it ends, or an asynchronous one first awaits. With all of them taken, the next requests wait,
    /// holding none, until one is free, as many as the application's <c>appRequestQueueLimit</c> lets wait, and the rest get
    /// 503. Defaults to 100 per processor the process may run on, but no more than 500 in a 32-bit process.
    /// </summary>
    public int MaxConcurrentThreads
    {
        get => maxConcurrentThreads;
        set => maxConcurrentThreads = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "An application needs one thread at least.");
    }

    /// <summary>
    /// With <see cref="SystemWebThreads.ThreadPool"/>, how many worker threads the host's thread pool starts without delay, at
    /// least: more than the most pages that block at once, with room for the server's own work and the requests that don't.
    /// The pool is the process's, so the most that any of its applications asks for holds for all of them, until the process
    /// ends, and a higher minimum that the pool has already stays. On a .NET 10 host the pool is .NET 10's, which has it as
    /// the application is mapped. On a .NET Framework host it is the process's one pool, which has it once ASP.NET has come up
    /// for an application on the thread pool, and keeps it as ASP.NET comes up for others, which lowers it. The library raises
    /// no maximum for it, and the log says if the pool keeps a lower minimum. With <see cref="SystemWebThreads.Dedicated"/>,
    /// any but 0 fails the mapping, as the application's pages then hold no thread of the pool's. Defaults to 0, which leaves
    /// the pool as the host has it.
    /// </summary>
    public int MinPoolThreads
    {
        get => minPoolThreads;
        set => minPoolThreads = value is >= 0 and <= short.MaxValue ? value : throw new ArgumentOutOfRangeException(nameof(value), value, value < 0 ? "A thread pool's minimum can't be negative." : "A thread pool has 32767 threads at most.");
    }

    /// <summary>
    /// How long creating a new AppDomain may take, with <see cref="SystemWebRecycling.Overlapped"/>, once those asked for
    /// before it are there, until the one it is to replace unloads all the same. The process can create no other meanwhile,
    /// for any application.
    /// </summary>
    internal TimeSpan OverlapTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How many bytes of a request's body to read before ASP.NET gets the request; a longer body it then reads as the client
    /// sends it. With <c>0</c> an application can answer before the client has sent any of the body, to refuse it say. With
    /// more than the longest body, ASP.NET gets every request whole, so a client that sends slowly holds no thread of
    /// ASP.NET's, but its body is all in memory. Kestrel's <c>MaxRequestBodySize</c> applies either way. Defaults to 49152,
    /// which is also IIS's <c>uploadReadAheadSize</c>.
    /// </summary>
    public int UploadReadAheadSize { get; set; } = 49152;

    /// <summary>
    /// How long to wait, when the host stops, for the application's requests to finish and its AppDomains to unload,
    /// one still being created included. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>, or anything over
    /// <see cref="int.MaxValue"/> milliseconds, some 24.8 days, waits as long as that takes. Defaults to 30 seconds.
    /// </summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Values for the application, which it finds with <c>AppDomain.CurrentDomain.GetData</c> under their names, in each of
    /// its AppDomains, from <c>Application_Start</c> on; not in <c>PreApplicationStartMethod</c> or <c>AppInitialize</c>
    /// code, which ASP.NET runs before they are published. A <c>null</c> value gives nothing. Each AppDomain gets its own
    /// copy of each, made as for <see cref="RequestValues"/>, from the values as they were when the application was mapped:
    /// the mapping copies the dictionary. It refuses with <see cref="ArgumentException"/> an empty name; a name under which
    /// ASP.NET or the .NET Framework keeps an AppDomain's own data or settings; a name that begins with <c>.</c>, since
    /// those are kept for ASP.NET's own; and a value that can't cross. A name the new AppDomain has data under already,
    /// which its start-up code may have set, fails its creation, as does a value whose type it can't load.
    /// </summary>
    public IDictionary<string, object?> ApplicationValues { get; } = new Dictionary<string, object?>();

    /// <summary>
    /// Values for each request, which the application finds in <c>HttpContext.Current.Items</c> under their names: for
    /// each name, a function of the host's <see cref="HttpContext"/> that gives the request's value, or <c>null</c> for none.
    /// They run once a request, in the mapping's middleware, before the request's body is read; not for a request the
    /// middleware answers itself, a redirect say, nor for those a new AppDomain warms up with. The application gets a copy,
    /// which the library makes of a <c>string</c>, <c>bool</c>, <c>char</c>, <c>sbyte</c>, <c>byte</c>, <c>short</c>,
    /// <c>ushort</c>, <c>int</c>, <c>uint</c>, <c>long</c>, <c>ulong</c>, <c>float</c>, <c>double</c>, <c>decimal</c>,
    /// <c>DateTime</c>, <c>DateTimeOffset</c>, <c>TimeSpan</c>, <c>Guid</c> or <c>byte[]</c>, by its exact type, and
    /// BinaryFormatter of anything else, whose type must then load in the application's AppDomain. What a function throws
    /// comes out of the middleware, and so does <see cref="InvalidOperationException"/> for a value BinaryFormatter can't
    /// serialize, or one that needs it on a .NET 10 host that hasn't turned it on. The mapping copies the dictionary, and
    /// refuses an empty name or a name without a function.
    /// </summary>
    public IDictionary<string, Func<HttpContext, object?>> RequestValues { get; } = new Dictionary<string, Func<HttpContext, object?>>();

}
