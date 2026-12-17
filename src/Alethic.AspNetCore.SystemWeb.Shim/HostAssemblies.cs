using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Compilation;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// The assemblies of a .NET Framework host whose own AppDomain the application runs in: what is in the host's folder, the
/// host's executable included. They are the application's, in place of a <c>bin</c> of its own: the runtime looks for
/// assemblies there, by the host's own binding redirects, and this has ASP.NET look there too.
/// </summary>
static class HostAssemblies
{

    /// <summary>
    /// Has ASP.NET compile the application's pages against the assemblies, and look in them for types named without an
    /// assembly and for <c>PreApplicationStartMethod</c>s, as it does with those in <c>bin</c>, and compile the pages again
    /// when the assemblies change. What <see cref="BuildManager.AddReferencedAssembly"/> and
    /// <see cref="BuildManager.AddCompilationDependency"/> do, which ASP.NET takes only from such a method.
    /// </summary>
    public static void Reference()
    {
        const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;

        var files = Files().ToArray();

        var references = (HashSet<Assembly>)(typeof(BuildManager).GetField("s_dynamicallyAddedReferencedAssembly", Static) ?? throw IntegratedApplication.Missing("BuildManager.s_dynamicallyAddedReferencedAssembly")).GetValue(null);
        foreach (var assembly in files.Select(Load))
            if (assembly != null)
                references.Add(assembly);

        var manager = (typeof(BuildManager).GetField("_theBuildManager", Static) ?? throw IntegratedApplication.Missing("BuildManager._theBuildManager")).GetValue(null);
        var hash = (typeof(BuildManager).GetField("_preAppStartHashCodeCombiner", Instance) ?? throw IntegratedApplication.Missing("BuildManager._preAppStartHashCodeCombiner")).GetValue(manager);
        var add = hash.GetType().GetMethod("AddObject", Instance, null, new[] { typeof(string) }, null) ?? throw IntegratedApplication.Missing("HashCodeCombiner.AddObject");
        foreach (var file in files)
            IntegratedApplication.Invoke(add, hash, $"{file.Name.ToLowerInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
    }

    static IEnumerable<FileInfo> Files()
    {
        var folder = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        return folder.GetFiles("*.dll").Concat(folder.GetFiles("*.exe")).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Loads an assembly by its name, as the application's own references to it do. <c>null</c> for a file that has none,
    /// a native library say, and for one that doesn't load, which is logged: whatever needs it says so itself.
    /// </summary>
    static Assembly? Load(FileInfo file)
    {
        AssemblyName name;
        try
        {
            name = AssemblyName.GetAssemblyName(file.FullName);
        }
        catch (BadImageFormatException)
        {
            return null;
        }

        try
        {
            return Assembly.Load(name);
        }
        catch (Exception e) when (e is IOException or BadImageFormatException)
        {
            HostCallbacks.TryLog(HostCallbacks.Warning, $"{file.Name}, in the host's folder, does not load, so the application's pages can't use it: ", e);
            return null;
        }
    }

}
