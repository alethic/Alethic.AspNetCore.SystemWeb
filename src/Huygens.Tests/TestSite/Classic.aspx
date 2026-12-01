<%@ Page Language="C#" ContentType="text/plain" EnableViewState="false" %><%@ Import Namespace="System.Web.Hosting" %>
<script runat="server">

    // Tries APIs that need the IIS integrated pipeline, or IIS itself, and reports what happens without them.

    delegate object Probe();

    void Report(string name, Probe probe)
    {
        string result;
        try
        {
            object value = probe();
            result = "ok: " + (value == null ? "(null)" : value.ToString());
        }
        catch (Exception e)
        {
            result = e.GetType().Name + ": " + e.Message;
        }

        Response.Write(name + " => " + result + "\n");
    }

</script>
<%
    Report("HttpRuntime.UsingIntegratedPipeline", delegate { return HttpRuntime.UsingIntegratedPipeline; });
    Report("HttpRuntime.IISVersion", delegate { return HttpRuntime.IISVersion; });
    Report("Response.Headers", delegate { return Response.Headers.Count; });
    Report("Request.Headers.Set", delegate { Request.Headers.Set("X-Probe", "1"); return "set"; });
    Report("Request.ServerVariables[SERVER_SOFTWARE]", delegate { return Request.ServerVariables["SERVER_SOFTWARE"]; });
    Report("Context.CurrentNotification", delegate { return Context.CurrentNotification; });
    Report("Response.SubStatusCode", delegate { return Response.SubStatusCode; });
    Report("Response.ClientDisconnectedToken", delegate { return Response.ClientDisconnectedToken.CanBeCanceled; });
    Report("Response.SupportsAsyncFlush", delegate { return Response.SupportsAsyncFlush; });
    Report("Request.LogonUserIdentity", delegate { return Request.LogonUserIdentity; });
    Report("Context.IsWebSocketRequest", delegate { return Context.IsWebSocketRequest; });
    Report("Request.GetBufferlessInputStream", delegate { return Request.GetBufferlessInputStream().CanRead; });
    Report("HostingEnvironment.QueueBackgroundWorkItem", delegate { HostingEnvironment.QueueBackgroundWorkItem(delegate(System.Threading.CancellationToken ct) { }); return "queued"; });
    Report("Server.TransferRequest", delegate { Server.TransferRequest("~/static.html"); return "transferred"; });
%>
