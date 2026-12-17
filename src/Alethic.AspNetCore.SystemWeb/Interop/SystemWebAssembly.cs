using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// The .NET Framework half of Alethic.AspNetCore.SystemWeb, <c>Alethic.AspNetCore.SystemWeb.Shim.dll</c>. The package's build targets make it a
/// <c>None</c> item of the application, so build and publish put it in a <c>systemweb</c> folder beside the
/// application. The .NET Framework default AppDomain loads it from there, by path, and so does each ASP.NET AppDomain,
/// from the same file: an application's <c>bin</c> stays as it is.
/// </summary>
static class SystemWebAssembly
{

    /// <summary>
    /// The assembly's file name.
    /// </summary>
    public const string AssemblyName = "Alethic.AspNetCore.SystemWeb.Shim.dll";

    const string FolderName = "systemweb";

    // only a success is kept: the systemweb folder can be put right while the process runs, for the next host to find
    static readonly Lazy<string> assembly = new Lazy<string>(Find, LazyThreadSafetyMode.PublicationOnly);

    /// <summary>
    /// The path of <c>Alethic.AspNetCore.SystemWeb.Shim.dll</c> beside the application, checked to be the version this assembly
    /// was built with.
    /// </summary>
    public static string Path => assembly.Value;

    static string Find()
    {
        var location = typeof(SystemWebAssembly).Assembly.Location;
        var directories = new[]
        {
            // beside this assembly; one loaded from bytes has no path
            string.IsNullOrEmpty(location) ? null : System.IO.Path.GetDirectoryName(location),

            // beside the application; a single-file .NET application has no assembly path
            AppContext.BaseDirectory,
#if NET
            // beside the executable: a single-file application that extracts all its files reports the folder it
            // extracts them to above, and leaves the files it doesn't bundle here
            System.IO.Path.GetDirectoryName(Environment.ProcessPath),
#endif
        };

        var folders = directories.Where(d => !string.IsNullOrEmpty(d)).Select(d => System.IO.Path.Combine(d!, FolderName)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var folder in folders)
        {
            var file = System.IO.Path.Combine(folder, AssemblyName);
            if (File.Exists(file))
            {
                CheckVersion(file);
                return file;
            }
        }

        throw new FileNotFoundException($"{AssemblyName} is not in a {FolderName} folder beside the application; looked in {string.Join(", ", folders)}. Building or publishing an application that references the Alethic.AspNetCore.SystemWeb package puts it there; an application deployed by hand needs its {FolderName} folder too.", AssemblyName);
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

}
