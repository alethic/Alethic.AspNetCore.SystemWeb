namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// What a change to the files of an application mapped with <c>MapSystemWeb</c> does to the AppDomain it runs in.
/// </summary>
public enum SystemWebRecycling
{

    /// <summary>
    /// ASP.NET recycles the application, as under IIS: after a change to what it runs on, <c>web.config</c>,
    /// <c>Global.asax</c>, <c>bin</c> or <c>App_Code</c> say, it unloads the AppDomain once its requests have finished, and
    /// the next request starts another. An edited page it compiles again, in the same AppDomain.
    /// </summary>
    OnChange,

    /// <summary>
    /// Nothing, until the process restarts. Once the application has started, ASP.NET watches none of its files, whatever
    /// <c>httpRuntime</c>'s <c>fcnMode</c> says in <c>web.config</c>. What it has read or compiled stays as it was, and so
    /// does what the application keeps until a file changes, in ASP.NET's cache or in a <c>MemoryCache</c> with a
    /// <c>HostFileChangeMonitor</c>; what it first needs later, the pages of a folder nobody has asked for yet say, it reads
    /// as it is by then, and a folder's own <c>web.config</c> again once nobody has asked for anything in the folder for a
    /// minute. So replace the files while the process is stopped. Static files are served as they are. ASP.NET still
    /// unloads an AppDomain in which it can't initialize the application, and the application can have its own unloaded, by
    /// calling <c>HttpRuntime.UnloadAppDomain()</c>, or with an <c>idleTimeout</c> in <c>web.config</c>'s
    /// <c>hostingEnvironment</c>; the next request then starts another, on the files as they are by then.
    /// </summary>
    Never,

}
