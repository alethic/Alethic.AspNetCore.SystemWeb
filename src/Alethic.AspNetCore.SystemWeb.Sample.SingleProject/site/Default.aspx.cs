using System;
using System.Web.UI;
using System.Web.UI.WebControls;

namespace Alethic.AspNetCore.SystemWeb.Sample.SingleProject;

/// <summary>
/// The code-behind of <c>Default.aspx</c>.
/// </summary>
public class DefaultPage : Page
{

    protected Label? Greeting;

    protected Button? Again;

    int Clicks
    {
        get => (int?)ViewState["Clicks"] ?? 0;
        set => ViewState["Clicks"] = value;
    }

    protected void Again_Click(object sender, EventArgs e) => Clicks++;

    protected override void OnPreRender(EventArgs e)
    {
        Greeting!.Text = $"Hello from {GetType().BaseType!.Assembly.GetName().Name}, in {AppDomain.CurrentDomain.FriendlyName}. Clicked {Clicks} times.";
        base.OnPreRender(e);
    }

}
