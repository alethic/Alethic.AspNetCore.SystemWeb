using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// The thread the host calls an entry point on, as it was before an application's code has run on it. The host has others run
/// there afterwards, and an application may have changed it: one that names it, say, could not do so a second time. Under IIS
/// the thread pool sees to that.
/// </summary>
readonly struct ApplicationThread
{

    static readonly FieldInfo? nameField = typeof(Thread).GetField("m_Name", BindingFlags.NonPublic | BindingFlags.Instance);

    // The thread's own cultures, null for none, as a new thread has: it then has its AppDomain's default,
    // CultureInfo.DefaultThreadCurrentCulture's or else the user's. The setter takes no null, and one given the culture the
    // thread read would keep that culture whatever the default became
    static readonly FieldInfo? cultureField = typeof(Thread).GetField("m_CurrentCulture", BindingFlags.NonPublic | BindingFlags.Instance);
    static readonly FieldInfo? uiCultureField = typeof(Thread).GetField("m_CurrentUICulture", BindingFlags.NonPublic | BindingFlags.Instance);

    // so that a wait for it ends at once: see CancelInterrupt
    static readonly ManualResetEvent alwaysSet = new ManualResetEvent(true);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    static extern bool OpenThreadToken(IntPtr thread, TokenAccessLevels access, bool openAsSelf, out IntPtr token);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    static extern bool SetThreadToken(IntPtr thread, IntPtr token);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool RevertToSelf();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern int GetThreadLocale();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern bool SetThreadLocale(int locale);

    readonly Thread thread;
    readonly string? name;
    readonly ThreadPriority priority;
    readonly bool isBackground;
    readonly CultureInfo? culture;
    readonly CultureInfo? uiCulture;

    // Windows', which setting the culture sets too
    readonly int locale;

    // ASP.NET's own, which has what follows a page's await go on in the request, comes and goes with each request; but where
    // the thread had none, ASP.NET leaves a plain one behind
    readonly SynchronizationContext? synchronizationContext;

    // of whom the host impersonates; 0 for nobody
    readonly IntPtr token;

    ApplicationThread(Thread thread, string? cancelled)
    {
        this.thread = thread;
        name = thread.Name;
        priority = thread.Priority;
        isBackground = thread.IsBackground;
        culture = (CultureInfo?)cultureField?.GetValue(thread);
        uiCulture = (CultureInfo?)uiCultureField?.GetValue(thread);
        locale = GetThreadLocale();
        synchronizationContext = SynchronizationContext.Current;
        if (!OpenThreadToken(GetCurrentThread(), TokenAccessLevels.Impersonate, true, out token))
            token = IntPtr.Zero;

        Cancelled = cancelled;
    }

    /// <summary>
    /// What <see cref="Enter"/> cancelled, as the log names it: <c>an abort</c>, <c>an interrupt</c>, or both; <c>null</c> for
    /// nothing.
    /// </summary>
    public string? Cancelled { get; }

    /// <summary>
    /// For the beginning of an entry point. Cancels an abort or an interrupt still pending from before, which an application
    /// asked for during or after the last request on this thread: it is not for this one. <see cref="Cancelled"/> says what
    /// was. Throws nothing.
    /// </summary>
    public static ApplicationThread Enter()
    {
        // first, as the wait that cancels an interrupt would have an abort begin
        var aborted = CancelAbort();
        var interrupted = CancelInterrupt();
        return new ApplicationThread(Thread.CurrentThread, aborted ? interrupted ? "an abort and an interrupt" : "an abort" : interrupted ? "an interrupt" : null);
    }

    /// <summary>
    /// For the <c>catch</c> of an entry point: ends an abort that the application has made of the thread itself, as IIS's entry
    /// point does. Some do to end a response. ASP.NET cancels only its own, <c>Response.End()</c>'s say. Any other goes on at the
    /// end of each <c>catch</c>, into native code from here, and on .NET Framework through the host's code after that. Returns
    /// whether there was one. Throws nothing.
    /// </summary>
    public static bool CancelAbort()
    {
        try
        {
            if ((Thread.CurrentThread.ThreadState & ThreadState.AbortRequested) == 0)
                return false;

            Thread.ResetAbort();
            return true;
        }
        catch (ThreadStateException)
        {
            // cancelled since
            return false;
        }
    }

    /// <summary>
    /// Cancels an interrupt that is still to come: one has the thread's next wait in the .NET Framework runtime throw, in
    /// whatever runs on the thread by then. On .NET Framework a thread of the host's waits for its next request in that runtime,
    /// and an interrupt ends that wait. On .NET 10 the thread waits outside it, where no interrupt reaches it, so one would come
    /// in the next request, which may be another application's. Returns whether there was one. Throws nothing.
    /// </summary>
    static bool CancelInterrupt()
    {
        try
        {
            // a wait that ends at once, though first it throws for an interrupt
            alwaysSet.WaitOne(0);
            return false;
        }
        catch (ThreadInterruptedException)
        {
            // and that was it
            return true;
        }
    }

    /// <summary>
    /// For the <c>finally</c> of an entry point: has the thread be as it was. ASP.NET puts back the principal itself, but not a
    /// culture that the application's <c>Init</c> sets as ASP.NET makes it an <c>HttpApplication</c>; and one that a request
    /// sets, it puts back as the culture it read, which on a thread with none of its own is its AppDomain's default of the
    /// moment, from then on. Throws nothing.
    /// </summary>
    public void Leave()
    {
        // one that has impersonated somebody, and not undone it, would have whatever runs here next do it as them
        if (token == IntPtr.Zero)
        {
            StopImpersonating();
        }
        else
        {
            if (!SetThreadToken(IntPtr.Zero, token))
                StopImpersonating();

            CloseHandle(token);
        }

        try
        {
            if (SynchronizationContext.Current != synchronizationContext)
                SynchronizationContext.SetSynchronizationContext(synchronizationContext);
        }
        catch
        {
            // as it is, then
        }

        try
        {
            // the fields themselves, none included, where the call has changed them
            if (cultureField != null && !ReferenceEquals(cultureField.GetValue(thread), culture))
                cultureField.SetValue(thread, culture);

            if (uiCultureField != null && !ReferenceEquals(uiCultureField.GetValue(thread), uiCulture))
                uiCultureField.SetValue(thread, uiCulture);

            if (GetThreadLocale() != locale)
                SetThreadLocale(locale);
        }
        catch
        {
            // as it is, then
        }

        try
        {
            if (thread.Name != name)
                nameField?.SetValue(thread, name);

            if (thread.Priority != priority)
                thread.Priority = priority;

            if (thread.IsBackground != isBackground)
                thread.IsBackground = isBackground;
        }
        catch
        {
            // as it is, then
        }
    }

    static void StopImpersonating()
    {
        if (RevertToSelf())
            return;

        // As .NET Framework does in this case, which has no cause anybody knows. FailFast writes its message to the Windows
        // Application event log, and the host's log has it too, if that can be had first. Not HttpRuntime's AppDomain ID: in
        // the default AppDomain that would start System.Web there
        var error = Marshal.GetLastWin32Error();
        try
        {
            HostCallbacks.Log(HostCallbacks.Error, LogEvents.CannotStopImpersonating, HostCallbacks.Token, $"A thread that an ASP.NET application has run on, in AppDomain {AppDomain.CurrentDomain.FriendlyName}, can't stop impersonating (error {error}), so the process ends.");
        }
        catch
        {
            // it ends all the same
        }

        Environment.FailFast("A thread that an ASP.NET application has run on can't stop impersonating.");
    }

}
