using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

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

    /// <summary>
    /// The assembly's file name.
    /// </summary>
    public const string AssemblyName = "Alethic.AspNetCore.SystemWeb.Shim.dll";

    const string FolderName = "systemweb";
    const string SymbolsName = "Alethic.AspNetCore.SystemWeb.Shim.pdb";

    /// <summary>
    /// How many times <see cref="Copy"/> tries to put a file in place.
    /// </summary>
    const int Attempts = 5;

    // only a success is kept: the systemweb folder can be put right while the process runs, for the next host to find
    static readonly Lazy<(string Path, byte[] Contents)> assembly = new Lazy<(string Path, byte[] Contents)>(Find, LazyThreadSafetyMode.PublicationOnly);

    /// <summary>
    /// The path of <c>Alethic.AspNetCore.SystemWeb.Shim.dll</c> beside the application, checked to be the version this assembly
    /// was built with.
    /// </summary>
    public static string Path => assembly.Value.Path;

    static (string Path, byte[] Contents) Find()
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

                // read once, as checked: whatever becomes of the file, this is what bin gets
                return (file, File.ReadAllBytes(file));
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

    /// <summary>
    /// Copies the assembly into a site's <c>bin</c> folder, if what is there differs, and returns whether it did. Any
    /// change to <c>bin</c> recycles a running application, so an identical copy is left alone. Its symbols go too if
    /// they can: they only give the assembly's stack traces line numbers, so failing to write them is logged, not thrown.
    /// </summary>
    public static bool DeployTo(string physicalPath, ILogger logger)
    {
        var bin = System.IO.Path.Combine(physicalPath, "bin");
        Directory.CreateDirectory(bin);

        var copied = Copy(assembly.Value.Contents, System.IO.Path.Combine(bin, AssemblyName));

        var symbols = System.IO.Path.ChangeExtension(Path, ".pdb");
        try
        {
            if (File.Exists(symbols))
                Copy(File.ReadAllBytes(symbols), System.IO.Path.Combine(bin, SymbolsName));
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            // a debugger ignores symbols that don't match the assembly, so an older copy left in bin does no harm
            logger.LogWarning(e, "Writing {Symbols} to {Bin} failed; stack traces from {Assembly} will have no line numbers.", SymbolsName, bin, AssemblyName);
        }

        return copied;
    }

    /// <summary>
    /// Writes a file unless it already holds the same bytes; through a temporary file, so a reader never sees half
    /// of it. Returns whether it wrote. Another host serving the same site may be writing the same file, or another
    /// process reading it in a way that keeps it from being replaced, so putting it in place is tried a few times.
    /// </summary>
    static bool Copy(byte[] contents, string target)
    {
        if (Holds(target, contents))
            return false;

        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // once: a folder that won't take a new file now won't take one in a moment either
            File.WriteAllBytes(temporary, contents);

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(target))
                        File.Replace(temporary, target, null);
                    else
                        File.Move(temporary, target);

                    return true;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // another process wrote the same bytes first
                    if (Holds(target, contents))
                        return false;

                    if (attempt == Attempts)
                        throw;

                    Thread.Sleep(100 * attempt);
                }
            }
        }
        finally
        {
            Delete(temporary);
        }
    }

    /// <summary>
    /// Whether a file holds exactly these bytes. It is read sharing everything, as <c>File.ReadAllBytes</c> does not,
    /// so one host's check never keeps another from replacing the file; a file that can't be read is taken to differ.
    /// </summary>
    static bool Holds(string file, byte[] contents)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length != contents.Length)
                return false;

            var bytes = new byte[contents.Length];
            for (var read = 0; read < bytes.Length;)
            {
                var count = stream.Read(bytes, read, bytes.Length - read);
                if (count == 0)
                    return false;

                read += count;
            }

            return bytes.AsSpan().SequenceEqual(contents);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes a file if it can: a temporary file left behind is only litter.
    /// </summary>
    static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {

        }
    }

}
