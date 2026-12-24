<%@ WebHandler Language="C#" Class="ThreadHandler" %>

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Remoting.Messaging;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

/// <summary>
/// Says which thread runs it, in what state that is, what a page before it left in its context, and whether what the host
/// puts in its logical call context reaches it. With min=n it has the thread pool start up to n threads at once, and with
/// minPorts=n up to n for I/O, and says how many that was before.
/// With wait=folder it holds its thread until there is a file go in that folder, or the folder is gone, and says there that
/// it has begun to; with hold=n too, n threads of the pool do that in its place, and with keep=n, a thread of its own
/// meanwhile keeps n more items queued to the pool than have begun, each holding the thread that runs it, for 75 seconds at
/// most: so whatever else this AppDomain queues to the pool waits behind them, however many threads the pool starts at once.
/// Without wait=, hold= and keep= do nothing.
/// With task=1 it waits for a task of its own.
/// With change=1 it leaves the thread with another name, priority and so on, and impersonating somebody, which change=2 has
/// Windows do, past .NET.
/// With abort=1 it aborts the thread, as some applications do to end a response; with late=n another thread does, n ms later;
/// with watch=folder another thread does once there is a file go in that folder, or interrupts it with interrupt=1 too. It says
/// there once it has asked for that, and once Abort or Interrupt has returned.
/// </summary>
public class ThreadHandler : IHttpHandler
{

    static readonly AsyncLocal<string> Local = new AsyncLocal<string>();

    [DllImport("kernel32.dll")]
    static extern int GetCurrentThreadId();

    [DllImport("advapi32.dll")]
    static extern bool ImpersonateSelf(int level);

    public bool IsReusable
    {
        get { return true; }
    }

    public void ProcessRequest(HttpContext context)
    {
        Thread thread = Thread.CurrentThread;
        context.Response.ContentType = "text/plain";
        context.Response.Write("thread: " + GetCurrentThreadId() + "\nisThreadPoolThread: " + thread.IsThreadPoolThread + "\n");
        context.Response.Write("state: " + (thread.Name ?? "no name") + ", " + thread.Priority + ", " + (thread.IsBackground ? "background" : "foreground") + ", " + thread.CurrentCulture.Name + (WindowsIdentity.GetCurrent(true) != null ? ", impersonating" : "") + "\n");

        int threads, ports, most, mostPorts, available, availablePorts;
        ThreadPool.GetMinThreads(out threads, out ports);
        ThreadPool.GetMaxThreads(out most, out mostPorts);
        ThreadPool.GetAvailableThreads(out available, out availablePorts);
        context.Response.Write("minThreads: " + threads + "\nminPorts: " + ports + "\nmaxThreads: " + most + "\nbusyThreads: " + (most - available) + "\n");
        context.Response.Write("fromHost: " + CallContext.LogicalGetData("host") + "\n");
        context.Response.Write("context: " + (Local.Value ?? CallContext.LogicalGetData("page") ?? CallContext.GetData("page") ?? "nothing") + "\n");
        string min = context.Request.QueryString["min"], minPorts = context.Request.QueryString["minPorts"];
        if (min != null || minPorts != null)
            ThreadPool.SetMinThreads(min != null ? int.Parse(min) : threads, minPorts != null ? int.Parse(minPorts) : ports);

        string folder = context.Request.QueryString["wait"];
        if (folder != null)
        {
            // made here, where a folder that makes no path fails the request: on another thread it would end the process
            string go = Path.Combine(folder, "go"), hold = context.Request.QueryString["hold"];
            if (hold != null)
            {
                for (int i = 0; i < int.Parse(hold); i++)
                    ThreadPool.QueueUserWorkItem(_ => Wait(folder, go));
            }
            else
            {
                int keep;
                if (int.TryParse(context.Request.QueryString["keep"], out keep) && keep > 0)
                    Keep(folder, go, keep);

                Wait(folder, go);
            }
        }

        if (context.Request.QueryString["task"] == "1")
            context.Response.Write("task: " + Task.Run(async () => { await Task.Delay(20); return "done"; }).Result + "\n");

        string change = context.Request.QueryString["change"];
        if (change != null)
        {
            thread.Name = "a page";
            thread.Priority = ThreadPriority.BelowNormal;
            thread.IsBackground = false;
            thread.CurrentCulture = new System.Globalization.CultureInfo("de-AT");
            Local.Value = "a local of the last";
            CallContext.LogicalSetData("page", "the last's");
            CallContext.SetData("page", "the last's");

            // itself, so that it does no harm
            if (change == "1")
                WindowsIdentity.GetCurrent().Impersonate();
            else
                ImpersonateSelf(2);
        }

        if (context.Request.QueryString["abort"] == "1")
            thread.Abort();

        string late = context.Request.QueryString["late"];
        if (late != null)
            new Thread(() => { Thread.Sleep(int.Parse(late)); thread.Abort(); }) { IsBackground = true }.Start();

        string watch = context.Request.QueryString["watch"];
        if (watch != null)
        {
            bool interrupt = context.Request.QueryString["interrupt"] == "1";
            new Thread(() => AbortOnGo(thread, watch, interrupt)) { IsBackground = true }.Start();
        }

        context.Response.Write("appDomain: " + HttpRuntime.AppDomainId + "\n");
    }

    static void AbortOnGo(Thread thread, string folder, bool interrupt)
    {
        while (!File.Exists(Path.Combine(folder, "go")))
            Thread.Sleep(20);

        if (interrupt)
        {
            thread.Interrupt();
            Say(folder, "asked");
        }
        else
        {
            // Abort returns only once the abort has begun, which a thread outside the .NET Framework runtime puts off
            new Thread(() => SayOnceAsked(thread, folder)) { IsBackground = true }.Start();
            thread.Abort();
        }

        Say(folder, "returned");
    }

    static void SayOnceAsked(Thread thread, string folder)
    {
        while ((thread.ThreadState & (ThreadState.AbortRequested | ThreadState.Aborted | ThreadState.Stopped)) == 0)
            Thread.Sleep(1);

        Say(folder, "asked");
    }

    static void Say(string folder, string what)
    {
        try
        {
            File.WriteAllText(Path.Combine(folder, what + "-" + Guid.NewGuid().ToString("N")), "");
        }
        catch (IOException)
        {
            // the test has gone, with its folder. Thrown on, it would end the process
        }
        catch (UnauthorizedAccessException)
        {

        }
    }

    static void Wait(string folder, string go)
    {
        Say(folder, "waits");
        while (!File.Exists(go) && Directory.Exists(folder))
            Thread.Sleep(20);
    }

    static void Keep(string folder, string go, int count)
    {
        ManualResetEvent release = new ManualResetEvent(false);
        new Thread(() =>
        {
            try
            {
                // by its full name: System.Diagnostics among the usings would make SayOnceAsked's ThreadState ambiguous
                System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
                int queued = 0, begun = 0;

                // from a thread that is not the pool's, so into this AppDomain's own queue, which the pool takes from in order:
                // a thread of the pool's would queue them in a queue of its own
                while (!File.Exists(go) && Directory.Exists(folder) && stopwatch.Elapsed < TimeSpan.FromSeconds(75))
                {
                    for (; queued - Volatile.Read(ref begun) < count; queued++)
                        ThreadPool.QueueUserWorkItem(_ => { Interlocked.Increment(ref begun); release.WaitOne(TimeSpan.FromSeconds(75)); });

                    Thread.Sleep(20);
                }
            }
            catch
            {
                // thrown on, it would end the process
            }
            finally
            {
                // never disposed: an item still queued waits on it once it begins
                release.Set();
            }
        }) { IsBackground = true }.Start();
    }

}
