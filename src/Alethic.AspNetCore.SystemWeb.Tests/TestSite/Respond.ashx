<%@ WebHandler Language="C#" Class="RespondHandler" %>

using System.Web;

/// <summary>
/// Sends the response its query describes: status and description; a header, header and value, through AppendHeader;
/// a cookie, cookie and cookieValue; then body, as text. With flush=1 the head goes out before the body. With close=1
/// the response is then flushed and the connection closed, Response.Close(), as a download might do it; with
/// close=bare it is closed with nothing flushed.
/// </summary>
public class RespondHandler : IHttpHandler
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

        // the code first: setting it clears the description
        if (request.QueryString["status"] != null)
            response.StatusCode = int.Parse(request.QueryString["status"]);
        if (request.QueryString["description"] != null)
            response.StatusDescription = request.QueryString["description"];

        if (request.QueryString["header"] != null)
            response.AppendHeader(request.QueryString["header"], request.QueryString["value"]);
        if (request.QueryString["cookie"] != null)
            response.Cookies.Add(new HttpCookie(request.QueryString["cookie"], request.QueryString["cookieValue"]));

        if (request.QueryString["flush"] == "1")
            response.Flush();

        response.Write(request.QueryString["body"]);

        string close = request.QueryString["close"];
        if (close == "1")
        {
            response.Flush();
            response.Close();
        }
        else if (close == "bare")
        {
            response.Close();
        }
    }

}
