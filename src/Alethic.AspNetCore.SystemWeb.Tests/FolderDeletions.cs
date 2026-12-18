using System.IO;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// A site whose <c>Application_Start</c> has ASP.NET no longer watch for folders deleted, which would restart the
/// application. ASP.NET has no setting for that alone, so many applications stop the watcher by reflection.
/// </summary>
static class FolderDeletions
{

    const string GlobalAsax = """
        <%@ Application Language="C#" %>
        <%@ Import Namespace="System.Reflection" %>
        <script runat="server">
            void Application_Start()
            {
                object monitor = typeof(HttpRuntime).GetProperty("FileChangesMonitor", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null, null);
                object folders = monitor.GetType().GetField("_dirMonSubdirs", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(monitor);
                folders.GetType().GetMethod("StopMonitoring", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(folders, null);
                Application["started"] = true;
            }
        </script>
        """;

    /// <summary>
    /// The page that says whether <c>Application_Start</c> came to its end, and what it then answers.
    /// </summary>
    public const string Page = "started/Started.aspx", Started = "started: True";

    /// <summary>
    /// Has <paramref name="site"/> ignore them.
    /// </summary>
    public static void Ignore(string site)
    {
        File.WriteAllText(Path.Combine(site, "Global.asax"), GlobalAsax);
        Directory.CreateDirectory(Path.Combine(site, "started"));
        File.WriteAllText(Path.Combine(site, Page), "<%@ Page Language=\"C#\" %>started: <%= Application[\"started\"] %>");
    }

}
