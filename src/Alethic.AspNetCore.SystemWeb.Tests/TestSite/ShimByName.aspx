<%@ Page Language="C#" ContentType="text/plain" EnableViewState="false" EnableSessionState="false" %><%
    // the library's assembly looked up by name, as remoting or an application's own reflection would look it up
    Type type = Type.GetType("Alethic.AspNetCore.SystemWeb.Shim.NativeHost, Alethic.AspNetCore.SystemWeb.Shim", false);
    Response.Write("location: " + (type == null ? "" : type.Assembly.Location) + "\n");
%>
