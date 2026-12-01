using System;
using System.Collections.Generic;

namespace Huygens
{

    /// <summary>
    /// Options for one classic ASP.NET application mapped onto the pipeline.
    /// </summary>
    public sealed class SystemWebApplicationOptions
    {

        /// <summary>
        /// The application's folder: where its <c>web.config</c> and <c>bin</c> folder are.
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
        /// Whether to create the application's AppDomain when the pipeline is built, rather than on the first request.
        /// Either way the AppDomain is created again whenever ASP.NET unloads it. Defaults to <c>true</c>.
        /// </summary>
        public bool StartImmediately { get; set; } = true;

        /// <summary>
        /// How long to wait, when the host stops, for the application's requests to finish and its AppDomain to unload.
        /// Defaults to 30 seconds.
        /// </summary>
        public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    }

}
