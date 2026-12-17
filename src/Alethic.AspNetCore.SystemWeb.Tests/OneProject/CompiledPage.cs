using System;
using System.Web.UI;
using System.Web.UI.WebControls;

namespace Alethic.AspNetCore.SystemWeb.Tests.OneProject;

/// <summary>
/// The code-behind of a page, compiled into the host.
/// </summary>
public class CompiledPage : Page
{

    protected Label? Text;

    protected override void OnLoad(EventArgs e)
    {
        Text!.Text = "set by the code-behind";
        base.OnLoad(e);
    }

}
