<%@ WebHandler Language="C#" Class="AppDomainHandler" %>

using System;
using System.Configuration;
using System.Globalization;
using System.Net;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Hosting;

// What the application finds in its AppDomain, one line each, so that a test can compare an AppDomain ASP.NET created
// with the default one.
public class AppDomainHandler : HttpTaskAsyncHandler
{

    public override async Task ProcessRequestAsync(HttpContext context)
    {
        var domain = AppDomain.CurrentDomain;
        var response = context.Response;
        response.ContentType = "text/plain";

        bool legacyPaths, throwDisposed;
        AppContext.TryGetSwitch("Switch.System.IO.UseLegacyPathHandling", out legacyPaths);
        AppContext.TryGetSwitch("Switch.System.Threading.ThrowExceptionIfDisposedCancellationTokenSource", out throwDisposed);

        // resumed with what the thread had when it first awaited, unless ASP.NET sees to it that the request's user wins
        var gate = new TaskCompletionSource<bool>();
        var later = PrincipalAfter(gate.Task);
        context.User = new GenericPrincipal(new GenericIdentity("someone"), new string[0]);
        Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
        await Task.Delay(20);
        gate.SetResult(true);
        var principal = await later;

        response.Write("Default: " + domain.IsDefaultAppDomain() + "\n");
        response.Write("BaseDirectory: " + domain.BaseDirectory + "\n");
        response.Write("ConfigurationFile: " + domain.SetupInformation.ConfigurationFile + "\n");
        response.Write("DataDirectory: " + domain.GetData("DataDirectory") + "\n");
        response.Write("CodegenDir: " + HttpRuntime.CodegenDir + "\n");
        response.Write("Greeting: " + ConfigurationManager.AppSettings["Greeting"] + "\n");
        response.Write("TargetFramework: " + HttpRuntime.TargetFramework + "\n");
        response.Write("RuntimeTargetFramework: " + domain.SetupInformation.TargetFrameworkName + "\n");
        response.Write("SecurityProtocol: " + ServicePointManager.SecurityProtocol + "\n");
        response.Write("LegacyPaths: " + legacyPaths + "\n");
        response.Write("ThrowDisposed: " + throwDisposed + "\n");
        bool own;
        AppContext.TryGetSwitch("Switch.Test", out own);
        response.Write("Switch.Test: " + own + "\n");
        response.Write("RegexTimeout: " + new Regex("a").MatchTimeout + "\n");
        response.Write("Principal: " + principal + "\n");
        response.Write("Culture: " + Thread.CurrentThread.CurrentCulture.Name + "\n");
        response.Write("Context: " + (HttpContext.Current == context) + "\n");
        response.Write("Manager: " + (domain.DomainManager == null ? "" : domain.DomainManager.GetType().Name) + "\n");
        response.Write("Trust: " + domain.IsFullyTrusted + " " + domain.IsHomogenous + "\n");
        response.Write("Shutdown: " + HostingEnvironment.ShutdownReason + "\n");
    }

    static async Task<string> PrincipalAfter(Task gate)
    {
        await gate;
        return Thread.CurrentPrincipal.Identity.Name;
    }

}
