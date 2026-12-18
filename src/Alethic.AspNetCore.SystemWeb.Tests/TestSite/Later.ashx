<%@ WebHandler Language="C#" Class="LaterHandler" %>

using System.Threading.Tasks;
using System.Web;

/// <summary>
/// Sends the file in App_Data that its query names, after an await: so a thread of the thread pool waits for the client as
/// that is flushed, or none with how=async.
/// </summary>
public class LaterHandler : HttpTaskAsyncHandler
{

    public override async Task ProcessRequestAsync(HttpContext context)
    {
        await Task.Delay(1);
        context.Response.TransmitFile(context.Server.MapPath("~/App_Data/" + context.Request.QueryString["file"]));
        if (context.Request.QueryString["how"] == "async")
            await context.Response.FlushAsync();
        else
            context.Response.Flush();
    }

}
