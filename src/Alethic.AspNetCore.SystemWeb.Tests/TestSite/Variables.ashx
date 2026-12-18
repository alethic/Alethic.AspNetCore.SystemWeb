<%@ WebHandler Language="C#" Class="VariablesHandler" %>

using System.Web;

/// <summary>
/// Writes every server variable ASP.NET lists, but for the two that repeat the headers, and what ASP.NET makes of the
/// connection.
/// </summary>
public class VariablesHandler : IHttpHandler
{

    public bool IsReusable
    {
        get { return true; }
    }

    public void ProcessRequest(HttpContext context)
    {
        HttpRequest request = context.Request;
        HttpResponse response = context.Response;

        response.ContentType = "text/plain";
        foreach (string name in request.ServerVariables)
            if (name != "ALL_HTTP" && name != "ALL_RAW")
                response.Write(name + ": " + request.ServerVariables[name] + "\n");

        response.Write("isSecureConnection: " + request.IsSecureConnection + "\n");
        response.Write("url: " + request.Url + "\n");
    }

}
