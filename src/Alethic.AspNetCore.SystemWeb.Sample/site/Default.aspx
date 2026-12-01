<%@ Page Language="C#" %>
<script runat="server">

    protected void Page_Load(object sender, EventArgs e)
    {
        if (!IsPostBack)
            ViewState["clicks"] = 0;
    }

    protected void Click(object sender, EventArgs e)
    {
        int clicks = (int)ViewState["clicks"] + 1;
        ViewState["clicks"] = clicks;
        Session["total"] = (Session["total"] == null ? 0 : (int)Session["total"]) + 1;
        Result.Text = "Clicked " + clicks + " time(s) on this page, " + Session["total"] + " in this session.";
    }

</script>
<!DOCTYPE html>
<html>
<head runat="server">
    <title>Alethic.AspNetCore.SystemWeb</title>
</head>
<body>
    <form runat="server">
        <h1>System.Web, served by Kestrel</h1>
        <p>
            This Web Forms page runs in classic ASP.NET on .NET Framework <%= Environment.Version %>, in AppDomain
            <%= HttpRuntime.AppDomainId %>, with no IIS.
        </p>
        <p>
            <asp:Button runat="server" Text="Post back" OnClick="Click" />
            <asp:Label ID="Result" runat="server" />
        </p>
    </form>
</body>
</html>
