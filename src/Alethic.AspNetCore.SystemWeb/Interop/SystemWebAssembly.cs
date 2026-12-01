using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

using Microsoft.Extensions.Logging;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// The .NET Framework half of Alethic.AspNetCore.SystemWeb, <c>Alethic.AspNetCore.SystemWeb.Shim.dll</c>. The package's build targets make it a
/// <c>None</c> item of the application, so build and publish put it in a <c>systemweb</c> folder beside the
/// application. The .NET Framework default AppDomain loads it from there, and
/// this library copies it into each site's <c>bin</c> folder, the only place an ASP.NET AppDomain loads application
/// assemblies from.
/// </summary>
static class SystemWebAssembly
{

    const string FolderName = "systemweb";
    const string AssemblyName = "Alethic.AspNetCore.SystemWeb.Shim.dll";
    const string SymbolsName = "Alethic.AspNetCore.SystemWeb.Shim.pdb";

    static readonly Lazy<string> path = new Lazy<string>(Find);

    /// <summary>
    /// The path of <c>Alethic.AspNetCore.SystemWeb.Shim.dll</c> beside the application, checked to be the version this assembly
    /// was built with.
    /// </summary>
    public static string Path => path.Value;

    static string Find()
    {
        // beside this assembly, else beside the application (a single-file .NET application has no assembly path)
        var candidates = new[] { System.IO.Path.GetDirectoryName(typeof(SystemWebAssembly).Assembly.Location), AppContext.BaseDirectory };
        foreach (var directory in candidates)
        {
            if (string.IsNullOrEmpty(directory))
                continue;

            var file = System.IO.Path.Combine(directory, FolderName, AssemblyName);
            if (File.Exists(file))
            {
                CheckVersion(file);
                return file;
            }
        }

        throw new FileNotFoundException($"{AssemblyName} is not in a {FolderName} folder beside the application. Building or publishing an application that references the Alethic.AspNetCore.SystemWeb package puts it there; an application deployed by hand needs its {FolderName} folder too.", AssemblyName);
    }

    /// <summary>
    /// The two halves pass raw memory between them, so they must come from the same build.
    /// </summary>
    static void CheckVersion(string file)
    {
        var expected = typeof(SystemWebAssembly).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var actual = FileVersionInfo.GetVersionInfo(file).ProductVersion;
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            throw new InvalidOperationException($"{file} is version {actual}, but this Alethic.AspNetCore.SystemWeb.dll is version {expected}. Both come from the same package; redeploy the application's {FolderName} folder.");
    }

    /// <summary>
    /// Copies the assembly into a site's <c>bin</c> folder, if what is there differs. Any change to <c>bin</c>
    /// recycles a running application, so an identical copy is left alone.
    /// </summary>
    public static void DeployTo(string physicalPath, ILogger logger)
    {
        var bin = System.IO.Path.Combine(physicalPath, "bin");
        Directory.CreateDirectory(bin);

        if (Copy(Path, System.IO.Path.Combine(bin, AssemblyName)))
            logger.LogInformation("Wrote {Assembly} to {Bin}.", AssemblyName, bin);

        var symbols = System.IO.Path.ChangeExtension(Path, ".pdb");
        if (File.Exists(symbols))
            Copy(symbols, System.IO.Path.Combine(bin, SymbolsName));
    }

    /// <summary>
    /// Copies a file unless the target already holds the same bytes; through a temporary file, so a reader never
    /// sees half of it. Returns whether it copied.
    /// </summary>
    static bool Copy(string source, string target)
    {
        var contents = File.ReadAllBytes(source);
        if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(contents))
            return false;

        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, contents);
        try
        {
            if (File.Exists(target))
                File.Replace(temporary, target, null);
            else
                File.Move(temporary, target);
        }
        catch (IOException) when (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(contents))
        {
            // another process wrote the same bytes first
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }

        return true;
    }

}
