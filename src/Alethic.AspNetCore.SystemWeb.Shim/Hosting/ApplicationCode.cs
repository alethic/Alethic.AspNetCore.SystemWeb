using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web;
using System.Web.Caching;
using System.Web.Compilation;

using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// The code this AppDomain runs: the assemblies in the application's <c>bin</c>, and those ASP.NET compiles, in Temporary
/// ASP.NET Files. All of an application's AppDomains use the same files, and ASP.NET counts on the last having gone when the
/// next starts. This sees to it that one that serves on beside the next keeps its own, and the next gets the new.
/// </summary>
static class ApplicationCode
{

    static HashSet<Assembly>? loadedBeforeParting;

    /// <summary>
    /// Whether the next AppDomain can have the code as it is by then while this one is still there. Not with
    /// <c>compilation</c>'s <c>optimizeCompilations</c>, with which ASP.NET compiles <c>App_Code</c> and the like into files
    /// of the same names each time: what one AppDomain has loaded from a file, the runtime gives the next that loads it.
    /// </summary>
    public static bool CanOverlap => !(bool)Internals.Property(typeof(BuildManager), "OptimizeCompilations").GetValue(null);

    /// <summary>
    /// Loads the assemblies in <c>bin</c> that ASP.NET compiles a page with, which are all but those <c>web.config</c> removes:
    /// what this AppDomain first needs once a deployment has replaced it wouldn't go with the rest. Translations of them, in
    /// folders named for the language, are still loaded as they are asked for.
    /// </summary>
    public static void LoadBin()
    {
        try
        {
            BuildManager.GetReferencedAssemblies();
        }
        catch
        {
            // a page it compiles fails the same way, and says why
        }
    }

    /// <summary>
    /// Parts this AppDomain's code from the next one's, which may start once this returns: for when ASP.NET has decided to
    /// unload this one.
    /// </summary>
    public static void Part()
    {
        var manager = Manager();
        TakeWhatPagesUse(manager);

        // A page first asked for by then the next may have compiled, for its own App_Code, which would be loaded here too,
        // beside this one's. So this one no longer looks in their folder, but in one that isn't there, and compiles the page
        // itself. Nor does it put any in the folder, as ASP.NET doesn't either by now
        var caches = (Array)Internals.Field(typeof(BuildManager), "_caches").GetValue(manager);
        var none = Activator.CreateInstance(Internals.Type("System.Web.Compilation.PrecompiledSiteDiskBuildResultCache"), BindingFlags.NonPublic | BindingFlags.Instance, null, [Path.Combine(HttpRuntime.CodegenDir, "none")], null);
        lock (manager)
            caches.SetValue(none, Array.IndexOf(caches, FolderCache(manager)));

        LoadTranslations();
        loadedBeforeParting = new HashSet<Assembly>(AppDomain.CurrentDomain.GetAssemblies());
    }

    /// <summary>
    /// Takes from the folder the controls, master pages and the like that the pages in use here were compiled for, though
    /// nobody may have asked for them yet: compiled again, a control would be of another type than the one its page casts it
    /// to.
    /// </summary>
    static void TakeWhatPagesUse(object manager)
    {
        var cache = (CacheStoreProvider)Internals.Property(typeof(Cache), "InternalCache").GetValue(HttpRuntime.Cache);
        var result = Internals.Type("System.Web.Compilation.BuildResult");
        var dependencies = Internals.Property(result, "VirtualPathDependencies");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var entries = cache.GetEnumerator(); entries.MoveNext();)
            if (result.IsInstanceOfType(entries.Value) && dependencies.GetValue(entries.Value) is ICollection files)
                paths.UnionWith(files.Cast<string>());

        // as it was when the page was compiled, whatever has become of its file since
        var find = Internals.Method(typeof(BuildManager), "GetVPathBuildResultFromCacheInternal", VirtualPath, typeof(bool));
        foreach (var path in paths)
        {
            try
            {
                Internals.Invoke(find, manager, Internals.Invoke(Internals.Method(VirtualPath, "Create", typeof(string)), null, path), false);
            }
            catch
            {
                // compiled again, then, if somebody asks for it
            }
        }
    }

    /// <summary>
    /// Loads the translations that go with what this AppDomain has loaded. The runtime loads those to a language once they are
    /// asked for, and the next AppDomain's start deletes what isn't loaded: the texts would then be the untranslated ones.
    /// </summary>
    static void LoadTranslations()
    {
        var languages = new DirectoryInfo(HttpRuntime.CodegenDir).GetDirectories();
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Where(IsCompiled))
            foreach (var language in languages.Where(l => File.Exists(Path.Combine(l.FullName, assembly.GetName().Name + ".resources.dll"))))
                assembly.GetSatelliteAssembly(CultureInfo.GetCultureInfo(language.Name));
    }

    /// <summary>
    /// Sees to it that the next AppDomain, about to be created, gets translations that have changed. With nothing but those
    /// changed in a folder of resources, ASP.NET compiles them into the files they were in before, which are loaded here, and
    /// it would get the texts from before. So it is to compile that folder under another name.
    /// </summary>
    public static void RenewTranslations()
    {
        var manager = Manager();
        List<object> folders;
        lock (manager)
            folders = ((IDictionary)Internals.Field(typeof(BuildManager), "_localResourcesAssemblies").GetValue(manager)).Cast<DictionaryEntry>().Where(f => f.Value != null).Select(f => f.Key).ToList();

        foreach (var folder in folders)
        {
            // of the pages, ASP.NET then compiles those in that folder again
            var name = (string)Internals.Invoke(Internals.Method(typeof(BuildManager), "GetLocalResourcesAssemblyName", VirtualPath), null, folder)!;
            if (HaveTranslationsChanged(manager, name))
                File.Delete(Path.Combine(HttpRuntime.CodegenDir, name + ".compiled"));
        }

        // all other code is compiled with these, so it compiles everything anew, which it does without this file
        if (HaveTranslationsChanged(manager, "App_GlobalResources"))
            File.Delete((string)Internals.Property(typeof(BuildManager), "WebHashFilePath").GetValue(null));
    }

    /// <summary>
    /// Whether ASP.NET would compile the translations in a folder of resources again, but not the folder's other resources.
    /// </summary>
    static bool HaveTranslationsChanged(object manager, string name)
    {
        var cache = FolderCache(manager);
        var compiled = Internals.Invoke(Internals.Method(cache.GetType(), "GetBuildResult", typeof(string)), cache, name);
        if (compiled == null)
            return false;

        var type = compiled.GetType();
        var folder = Internals.Property(type, "VirtualPath").GetValue(compiled);
        var now = Internals.Invoke(Internals.Method(Internals.Type("System.Web.Util.HashCodeCombiner"), "GetDirectoryHash", VirtualPath), null, folder);
        return !Equals(now, Internals.Property(type, "ResourcesDependenciesHash").GetValue(compiled));
    }

    /// <summary>
    /// Puts aside what is left of an <c>App_Code</c> that has changed since, as this AppDomain takes over from the one that
    /// has it loaded, for which ASP.NET couldn't delete it. Objects of its types, kept in view state or in session state
    /// outside the process, name it, and the runtime would load it for them here. Where it doesn't find it, ASP.NET gives it
    /// this AppDomain's. The other one can compile no more pages from here on.
    /// </summary>
    public static void PutAsideReplaced()
    {
        const string Marker = ".delete";
        foreach (var marker in Directory.GetFiles(HttpRuntime.CodegenDir, "App_*.dll" + Marker))
        {
            var name = Path.GetFileName(marker);
            if (name.StartsWith("App_Code.", StringComparison.Ordinal) || name.StartsWith("App_SubCode_", StringComparison.Ordinal))
                Internals.Invoke(Internals.Method(Internals.Type("System.Web.UI.Util"), "RemoveOrRenameFile", typeof(string)), null, marker.Substring(0, marker.Length - Marker.Length));
        }
    }

    /// <summary>
    /// Has ASP.NET delete what this AppDomain has compiled since <see cref="Part"/>, which no other uses, when the
    /// application next starts. Throws nothing.
    /// </summary>
    public static void Discard()
    {
        if (loadedBeforeParting == null)
            return;

        try
        {
            // ASP.NET does so itself with what it compiles in an AppDomain it has decided to unload, as it puts it in the folder
            var cache = FolderCache(Manager());
            var discard = Internals.Method(Internals.Type("System.Web.Compilation.DiskBuildResultCache"), "MarkAssemblyAndRelatedFilesForDeletion", typeof(string));
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Except(loadedBeforeParting).Where(IsCompiled))
                Internals.Invoke(discard, cache, assembly.GetName().Name);
        }
        catch (Exception e)
        {
            HostCallbacks.TryLog(HostCallbacks.Debug, LogEvents.CompiledKept, HostCallbacks.Token, "Something an AppDomain compiled before it unloaded stays in Temporary ASP.NET Files.", e);
        }
    }

    static Type VirtualPath => Internals.Type("System.Web.VirtualPath");

    static object Manager() => Internals.Field(typeof(BuildManager), "_theBuildManager").GetValue(null);

    /// <summary>
    /// What ASP.NET looks in the folder with, and puts there what it has compiled.
    /// </summary>
    static object FolderCache(object manager) => Internals.Field(typeof(BuildManager), "_codeGenCache").GetValue(manager);

    static bool IsCompiled(Assembly assembly) =>
        !assembly.IsDynamic && assembly.Location != "" && string.Equals(Path.GetDirectoryName(assembly.Location), HttpRuntime.CodegenDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

}
