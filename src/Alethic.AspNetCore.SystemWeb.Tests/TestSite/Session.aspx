<%@ Page Language="C#" ContentType="text/plain" EnableViewState="false" EnableSessionState="true" %><%
    // all of the request's body, while others of the same session wait
    long length = Request.InputStream.Length;
    int count = Session["count"] == null ? 0 : (int)Session["count"];
    count++;
    Session["count"] = count;
    Response.Write("session: " + Session.SessionID + "\n");
    Response.Write("count: " + count + "\n");
    Response.Write("length: " + length + "\n");
    Response.Write("appDomain: " + AppDomain.CurrentDomain.Id + "\n");
%>
