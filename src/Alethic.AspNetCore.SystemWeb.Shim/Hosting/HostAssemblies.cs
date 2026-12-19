using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Compilation;

using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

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
    /// <param name="token">The host token of the integrated application, which its lines are about.</param>
    public static void Reference(long token)
    {
        var files = Files().ToArray();

        var references = (HashSet<Assembly>)Internals.Field(typeof(BuildManager), "s_dynamicallyAddedReferencedAssembly").GetValue(null);
        foreach (var assembly in files.Select(file => Load(file, token)))
            if (assembly != null)
                references.Add(assembly);

        var manager = Internals.Field(typeof(BuildManager), "_theBuildManager").GetValue(null);
        var hash = Internals.Field(typeof(BuildManager), "_preAppStartHashCodeCombiner").GetValue(manager);
        var add = Internals.Method(hash.GetType(), "AddObject", typeof(string));
        foreach (var file in files)
            Internals.Invoke(add, hash, $"{file.Name.ToLowerInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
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
    static Assembly? Load(FileInfo file, long token)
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
            // the message built inside the guard, out of memory included
            try
            {
                HostCallbacks.Log(HostCallbacks.Warning, LogEvents.HostAssemblyNotLoaded, token, $"{file.Name}, in the host's folder, does not load, so the application's pages can't use it.", e);
            }
            catch
            {

            }

            return null;
        }
    }

}
