<%@ WebHandler Language="C#" Class="UserHandler" %>

using System;
using System.IO;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Web;

/// <summary>
/// Writes whom ASP.NET takes the request to come from, and whose account its thread runs under. With wait=1, only once the
/// file App_Data\go is there, when the call that brought the request has long returned; App_Data\waiting says that it waits.
/// </summary>
public class UserHandler : HttpTaskAsyncHandler
{

    public override async Task ProcessRequestAsync(HttpContext context)
    {
        if (context.Request.QueryString["wait"] == "1")
        {
            File.WriteAllText(context.Server.MapPath("~/App_Data/waiting"), "");
            while (!File.Exists(context.Server.MapPath("~/App_Data/go")))
                await Task.Delay(50);
        }

        HttpRequest request = context.Request;
        HttpResponse response = context.Response;

        response.ContentType = "text/plain";
        response.Write("method: " + request.HttpMethod + "\n");
        foreach (string name in new string[] { "AUTH_TYPE", "AUTH_USER", "LOGON_USER", "REMOTE_USER" })
            response.Write(name + ": " + request.ServerVariables[name] + "\n");

        Write(response, "user", context.User.Identity);
        Write(response, "logonUser", request.LogonUserIdentity);
        response.Write("logonUserLevel: " + request.LogonUserIdentity.ImpersonationLevel + "\n");
        using (WindowsIdentity thread = WindowsIdentity.GetCurrent())
            response.Write("thread: " + thread.Name + "\n");
    }

    static void Write(HttpResponse response, string name, IIdentity identity)
    {
        response.Write(name + ": " + identity.Name + "\n");
        response.Write(name + "IsAuthenticated: " + identity.IsAuthenticated + "\n");
        response.Write(name + "Type: " + identity.AuthenticationType + "\n");
    }

}
