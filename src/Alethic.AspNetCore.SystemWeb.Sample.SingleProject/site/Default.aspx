<%@ Page Language="C#" CodeBehind="Default.aspx.cs" Inherits="Alethic.AspNetCore.SystemWeb.Sample.SingleProject.DefaultPage" %>
<!DOCTYPE html>
<html>
<head runat="server"><title>One project</title></head>
<body>
    <form runat="server">
        <p><asp:Label ID="Greeting" runat="server" /></p>
        <p><asp:Button ID="Again" runat="server" Text="Again" OnClick="Again_Click" /></p>
    </form>
</body>
</html>
