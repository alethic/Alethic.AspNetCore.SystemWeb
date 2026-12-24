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
/// minPorts=n up to n for I/O, and says how many that was before; with max=n it lets the pool have n worker threads at
/// most, and says how many it might have before. With wait=folder it holds its thread until there is a file go in that
/// folder, and says there that it has begun to; with hold=n too, n threads of the pool do that in its place.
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

        string max = context.Request.QueryString["max"];
        if (max != null)
            ThreadPool.SetMaxThreads(int.Parse(max), mostPorts);

        string folder = context.Request.QueryString["wait"], hold = context.Request.QueryString["hold"];
        if (hold != null)
        {
            for (int i = 0; i < int.Parse(hold); i++)
                ThreadPool.QueueUserWorkItem(_ => Wait(folder));
        }
        else if (folder != null)
        {
            Wait(folder);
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

    static void Wait(string folder)
    {
        File.WriteAllText(Path.Combine(folder, "waits-" + Guid.NewGuid().ToString("N")), "");
        while (!File.Exists(Path.Combine(folder, "go")))
            Thread.Sleep(20);
    }

}
