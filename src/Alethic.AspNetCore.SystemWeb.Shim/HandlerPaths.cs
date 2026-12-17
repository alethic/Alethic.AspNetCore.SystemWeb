using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Web.Configuration;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// The paths of the application's handlers in <c>system.web/httpHandlers</c>, ASP.NET's own included:
/// <c>elmah.axd</c>, <c>*_AppService.axd</c>, <c>*.svc</c>. IIS splits path info at these whether or not a file is
/// there. Lives in the ASP.NET AppDomain.
/// </summary>
static class HandlerPaths
{

    /// <summary>
    /// Each configuration's paths as one pattern, kept as long as ASP.NET keeps that configuration. A changed
    /// <c>web.config</c> comes with a new AppDomain, so a pattern never goes stale.
    /// </summary>
    static readonly ConditionalWeakTable<HttpHandlersSection, Regex> patterns = new ConditionalWeakTable<HttpHandlersSection, Regex>();

    /// <summary>
    /// Whether a handler's path other than the catch-all <c>*</c> matches the end of <paramref name="virtualPath"/>, as
    /// ASP.NET matches a request's file path. The handlers are those that apply at <paramref name="virtualPath"/>, so
    /// one added in a <c>location</c>, as ELMAH's package adds its own, counts. If the configuration can't be read, none
    /// matches, and ASP.NET reports the error itself.
    /// </summary>
    public static bool IsMatch(string virtualPath)
    {
        try
        {
            return WebConfigurationManager.GetSection("system.web/httpHandlers", virtualPath) is HttpHandlersSection section
                && patterns.GetValue(section, Compile).IsMatch(virtualPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Builds the pattern as System.Web's own <c>WildcardUrl</c> builds each path's: a comma separates alternatives, a
    /// <c>*</c> stands for any characters but <c>/</c> and a <c>?</c> for one, and a path matches from the start of a
    /// segment to the end, ignoring case.
    /// </summary>
    static Regex Compile(HttpHandlersSection section)
    {
        var alternatives = new List<string>();
        foreach (HttpHandlerAction handler in section.Handlers)
            foreach (var path in handler.Path.Split(','))
                if (path.Length > 0 && path != "*")
                    alternatives.Add(Regex.Escape(path).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]"));

        if (alternatives.Count == 0)
            return new Regex("(?!)");

        return new Regex(@"(?:\A|(?<=/))(?:" + string.Join("|", alternatives) + @")\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.RightToLeft);
    }

}
