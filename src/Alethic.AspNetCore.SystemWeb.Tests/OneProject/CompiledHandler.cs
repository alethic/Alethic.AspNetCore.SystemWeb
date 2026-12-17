using System.Web;

namespace Alethic.AspNetCore.SystemWeb.Tests.OneProject;

/// <summary>
/// A handler compiled into the host, which <c>web.config</c> names without its assembly. Says what start-up code has run.
/// </summary>
public class CompiledHandler : IHttpHandler
{

    public bool IsReusable => true;

    public void ProcessRequest(HttpContext context) => context.Response.Write($"PreApplicationStart: {Global.PreStarted}, Application_Start: {Global.Started}");

}
