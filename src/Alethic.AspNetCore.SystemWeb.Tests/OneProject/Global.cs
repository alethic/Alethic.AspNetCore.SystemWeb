using System;
using System.Web;

using Alethic.AspNetCore.SystemWeb.Tests.OneProject;

[assembly: PreApplicationStartMethod(typeof(Global), nameof(Global.PreStart))]

namespace Alethic.AspNetCore.SystemWeb.Tests.OneProject;

/// <summary>
/// The class of a <c>Global.asax</c>, compiled into the host, with a method ASP.NET calls before the application starts.
/// </summary>
public class Global : HttpApplication
{

    public static bool PreStarted { get; private set; }

    public static bool Started { get; private set; }

    public static void PreStart() => PreStarted = true;

    protected void Application_Start(object sender, EventArgs e) => Started = true;

}
