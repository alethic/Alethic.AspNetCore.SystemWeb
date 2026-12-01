<%@ Page Language="C#" ContentType="text/plain" EnableViewState="false" EnableSessionState="true" %><%
    int count = Session["count"] == null ? 0 : (int)Session["count"];
    count++;
    Session["count"] = count;
    Response.Write("session: " + Session.SessionID + "\n");
    Response.Write("count: " + count + "\n");
    Response.Write("appDomain: " + AppDomain.CurrentDomain.Id + "\n");
%>
