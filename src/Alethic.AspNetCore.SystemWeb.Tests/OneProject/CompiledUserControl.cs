using System.Web.UI;

namespace Alethic.AspNetCore.SystemWeb.Tests.OneProject;

/// <summary>
/// The code-behind of a user control, compiled into the host.
/// </summary>
public class CompiledUserControl : UserControl
{

    protected string Said => "said by the user control";

}
