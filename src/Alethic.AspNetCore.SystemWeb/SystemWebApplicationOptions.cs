using System;
using System.Collections.Generic;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// Options for one classic ASP.NET application mapped onto the pipeline.
/// </summary>
public sealed class SystemWebApplicationOptions
{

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
    /// request; an application ASP.NET cannot initialize then fails <c>MapSystemWeb</c>. After ASP.NET unloads an
    /// AppDomain (a <c>web.config</c> or <c>bin</c> change, say), the next request creates the next, whatever this is
    /// set to. Creating an AppDomain runs the application's <c>PreApplicationStartMethod</c> and
    /// <c>AppInitialize</c> code; ASP.NET raises <c>Application_Start</c> on an AppDomain's first request either way.
    /// Defaults to <c>true</c>.
    /// </summary>
    public bool StartImmediately { get; set; } = true;

    /// <summary>
    /// What a change to the application's files does to the AppDomain it runs in: has ASP.NET recycle it, as under IIS, or
    /// nothing until the process restarts. An application mapped with <c>MapIntegratedSystemWeb</c>, which runs in the
    /// host's own AppDomain, never recycles, whatever this is set to. Defaults to <see cref="SystemWebRecycling.OnChange"/>.
    /// </summary>
    public SystemWebRecycling Recycling { get; set; } = SystemWebRecycling.OnChange;

    /// <summary>
    /// How long to wait, when the host stops, for the application's requests to finish and its AppDomains to unload,
    /// one still being created included. Defaults to 30 seconds.
    /// </summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

}
