using System.Web.UI;

namespace Alethic.AspNetCore.SystemWeb.Tests.OneProject;

/// <summary>
/// A control without markup, compiled into the host, which <c>web.config</c> gives a tag prefix.
/// </summary>
public class CompiledControl : Control
{

    protected override void Render(HtmlTextWriter writer) => writer.Write("rendered by the control");

}
