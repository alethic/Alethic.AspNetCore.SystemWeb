<%@ Page Language="C#" ContentType="text/plain" EnableViewState="false" EnableSessionState="false" %><%@ Import Namespace="System.IO" %><%
    if (Request.QueryString["redirect"] != null)
        Response.Redirect(Request.QueryString["redirect"] == "raw" ? Request.RawUrl : "Other.aspx");
    Response.Write("method: " + Request.HttpMethod + "\n");
    Response.Write("path: " + Request.Path + "\n");
    Response.Write("filePath: " + Request.FilePath + "\n");
    Response.Write("pathInfo: " + Request.PathInfo + "\n");
    Response.Write("rawUrl: " + Request.RawUrl + "\n");
    Response.Write("url: " + Request.Url + "\n");
    Response.Write("physicalPath: " + Request.PhysicalPath + "\n");
    foreach (string name in new string[] { "PATH_INFO", "SCRIPT_NAME", "URL" })
        Response.Write("serverVariable[" + name + "]: " + Request.ServerVariables[name] + "\n");
    Response.Write("userHostAddress: " + Request.UserHostAddress + "\n");
    Response.Write("isLocal: " + Request.IsLocal + "\n");
    foreach (string key in Request.QueryString)
        Response.Write("query[" + key + "]: " + Request.QueryString[key] + "\n");
    foreach (string key in Request.Headers)
        Response.Write("header[" + key + "]: " + Request.Headers[key] + "\n");
    foreach (string key in Request.Cookies)
        Response.Write("cookie[" + key + "]: " + Request.Cookies[key].Value + "\n");
    foreach (string key in Request.Form)
        Response.Write("form[" + key + "]: " + Request.Form[key] + "\n");
    Request.InputStream.Position = 0;
    using (StreamReader reader = new StreamReader(Request.InputStream, Request.ContentEncoding))
        Response.Write("body: " + reader.ReadToEnd() + "\n");
    Response.Write("greeting: " + System.Configuration.ConfigurationManager.AppSettings["Greeting"] + "\n");
    Response.Write("appDomain: " + AppDomain.CurrentDomain.Id + " " + HttpRuntime.AppDomainId + "\n");
    Response.Write("appId: " + HttpRuntime.AppDomainAppId + "\n");
    Response.Write("codegenDir: " + HttpRuntime.CodegenDir + "\n");
    Response.Write("shutdownReason: " + System.Web.Hosting.HostingEnvironment.ShutdownReason + "\n");
%>
