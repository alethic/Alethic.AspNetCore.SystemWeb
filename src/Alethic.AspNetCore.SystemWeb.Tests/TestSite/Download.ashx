<%@ WebHandler Language="C#" Class="DownloadHandler" %>

using System;
using System.IO;
using System.Threading;
using System.Web;

/// <summary>
/// Sends a file in App_Data, or the part of it that offset and length say, between two words, the way its query's how says.
/// Then, if it says so, flushes that and overwrites or deletes the file, as applications do with temporary ones; or deletes it
/// too soon, flushes that itself or not, and may go on as if nothing were wrong; or flushes it as the account that has signed
/// in. With begun=1, the first word goes out by itself, and the rest once there is a file of the same name with .go after it.
/// </summary>
public class DownloadHandler : IHttpHandler
{

    public bool IsReusable
    {
        get { return true; }
    }

    public void ProcessRequest(HttpContext context)
    {
        HttpRequest request = context.Request;
        HttpResponse response = context.Response;
        string file = context.Server.MapPath("~/App_Data/" + request.QueryString["file"]);
        long offset = long.Parse(request.QueryString["offset"] ?? "0");
        long length = long.Parse(request.QueryString["length"] ?? "-1");

        response.ContentType = "application/octet-stream";
        response.Write("before");
        if (request.QueryString["begun"] == "1")
        {
            response.Flush();
            for (int i = 0; i < 600 && !File.Exists(file + ".go"); i++)
                Thread.Sleep(50);
        }

        switch (request.QueryString["how"])
        {
            case "transmit":
                response.TransmitFile(file, offset, length);
                break;
            case "write":
                if (length < 0)
                    response.WriteFile(file);
                else
                    response.WriteFile(file, offset, length);
                break;
            case "memory":
                response.WriteFile(file, true);
                break;
            case "handle":
                using (FileStream stream = File.OpenRead(file))
                    response.WriteFile(stream.SafeFileHandle.DangerousGetHandle(), offset, length < 0 ? stream.Length : length);
                break;
        }

        switch (request.QueryString["then"])
        {
            case "overwrite":
                response.Flush();
                File.WriteAllText(file, "overwritten");
                break;
            case "delete":
                response.Flush();
                File.Delete(file);
                break;
            case "lose":
                File.Delete(file);
                break;
            case "loseandflush":
                File.Delete(file);
                response.Flush();
                break;
            case "loseandgoon":
                File.Delete(file);
                for (int i = 0; i < 3; i++)
                {
                    try
                    {
                        response.Flush();
                    }
                    catch (Exception)
                    {
                        response.Clear();
                    }
                }
                break;
            case "impersonate":
                using (request.LogonUserIdentity.Impersonate())
                    response.Flush();
                break;
        }

        response.Write("after");
    }

}
