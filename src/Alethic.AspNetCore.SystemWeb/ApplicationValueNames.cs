using System;
using System.Collections.Generic;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// The names an application value can't have: those that ASP.NET or the .NET Framework use for an AppDomain's data, or
/// that <c>AppDomain.SetData</c> or <c>GetData</c> take for the AppDomain's settings rather than its data; and those that
/// start with <c>.</c>, kept for ASP.NET's own. Compared as the AppDomain compares them, ordinally.
/// </summary>
static class ApplicationValueNames
{

    /// <summary>
    /// The names that aren't data of the application's. The 16 that <c>AppDomainSetup.Locate</c> knows, which
    /// <c>SetData</c> writes into the AppDomain's loader settings; <c>LOADER_OPTIMIZATION</c>, which <c>GetData</c>
    /// answers itself, from the AppDomain's setup, so that it is never <c>null</c>, and never what <c>SetData</c>
    /// stored under it; three that <c>AppDomain.SetDataHelper</c> and <c>AppContext.BaseDirectory</c> treat apart; and
    /// the literal names that mscorlib, System, System.Configuration, System.Core, System.Data and System.Web pass to
    /// <c>GetData</c> or <c>SetData</c>, <c>DataDirectory</c> among them, which ASP.NET sets before the values are
    /// published.
    /// </summary>
    static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.Ordinal)
    {
        "APPBASE",
        "APP_CONFIG_FILE",
        "APP_CONFIG_BLOB",
        "APP_NAME",
        "BINPATH_PROBE_ONLY",
        "CACHE_BASE",
        "CODE_DOWNLOAD_DISABLED",
        "DEV_PATH",
        "DISALLOW_APP",
        "DISALLOW_APP_BASE_PROBING",
        "DISALLOW_APP_REDIRECTS",
        "DYNAMIC_BASE",
        "FORCE_CACHE_INSTALL",
        "LICENSE_FILE",
        "PRIVATE_BINPATH",
        "SHADOW_COPY_DIRS",
        "LOADER_OPTIMIZATION",
        "TargetFrameworkName",
        "IgnoreSystemPolicy",
        "APP_CONTEXT_BASE_DIRECTORY",
        "DataDirectory",
        "ASPNET_TARGETFRAMEWORK",
        "REGEX_DEFAULT_MATCH_TIMEOUT",
        "ALLOW_LOCALDB_IN_PARTIAL_TRUST",
        "ASP.NET Domain Trace",
        "ConfigurationBuilders.IgnoreLoadFailure",
        "System.Data.DataSetDefaultAllowedTypes",
    };

    /// <summary>
    /// Whether <paramref name="name"/> is one of the names above, under which ASP.NET or the .NET Framework keeps an
    /// AppDomain's own data or settings.
    /// </summary>
    public static bool IsReserved(string name) => Reserved.Contains(name);

    /// <summary>
    /// Whether <paramref name="name"/> starts with <c>.</c>, as ASP.NET's own do (<c>.appPath</c>, <c>.appVPath</c> and
    /// the like): an application value can't have such a name, kept for ASP.NET's own whether ASP.NET uses it or not.
    /// </summary>
    public static bool IsKeptForAspNet(string name) => name.StartsWith(".", StringComparison.Ordinal);

}
