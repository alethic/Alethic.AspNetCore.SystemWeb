<%@ Page Language="C#" %>
<script runat="server">

    protected void Page_Load(object sender, EventArgs e)
    {
        if (!IsPostBack)
            ViewState["clicks"] = 0;
    }

    protected void Go_Click(object sender, EventArgs e)
    {
        int clicks = (int)ViewState["clicks"] + 1;
        ViewState["clicks"] = clicks;
        Result.Text = "Hello, " + Server.HtmlEncode(Name.Text) + ". Postback " + clicks + ".";
    }

</script>
<!DOCTYPE html>
<html>
<head runat="server">
    <title>Web Forms on Kestrel</title>
</head>
<body>
    <form id="form1" runat="server">
        <p>
            Name: <asp:TextBox ID="Name" runat="server" />
            <asp:Button ID="Go" runat="server" Text="Go" OnClick="Go_Click" />
        </p>
        <p id="result"><asp:Label ID="Result" runat="server" /></p>
        <p>AppDomain: <%= AppDomain.CurrentDomain.Id %> (<%= HttpRuntime.AppDomainId %>), integrated pipeline: <%= HttpRuntime.UsingIntegratedPipeline %></p>
    </form>
</body>
</html>
