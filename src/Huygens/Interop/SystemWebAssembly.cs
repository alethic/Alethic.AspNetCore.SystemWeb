using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

using Microsoft.Extensions.Logging;

namespace Huygens.Interop
{

    /// <summary>
    /// The .NET Framework half of Huygens, embedded in this assembly. It is written out twice: to a cache directory, from
    /// which the .NET Framework default AppDomain loads it, and to each site's <c>bin</c> folder, the only place an
    /// ASP.NET AppDomain loads application assemblies from. Loading from the cache keeps the copy in <c>bin</c>
    /// unlocked, so deploying the site still works while the host runs.
    /// </summary>
    static class SystemWebAssembly
    {

        const string AssemblyName = "Huygens.SystemWeb.dll";
        const string SymbolsName = "Huygens.SystemWeb.pdb";

        static readonly Lazy<byte[]> assembly = new Lazy<byte[]>(() => Read(AssemblyName) ?? throw new InvalidOperationException($"{AssemblyName} is not embedded in Huygens."));
        static readonly Lazy<byte[]?> symbols = new Lazy<byte[]?>(() => Read(SymbolsName));

        static byte[]? Read(string name)
        {
            using var stream = typeof(SystemWebAssembly).Assembly.GetManifestResourceStream(name);
            if (stream == null)
                return null;

            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }

        /// <summary>
        /// Writes the assembly to a directory named for its contents, under the temporary directory, and returns its
        /// path. Processes running the same version share it.
        /// </summary>
        public static string ExtractToCache()
        {
            byte[] hash;
            using (var sha = SHA256.Create())
                hash = sha.ComputeHash(assembly.Value);

            var directory = Path.Combine(Path.GetTempPath(), "Huygens", string.Concat(hash.Take(8).Select(b => b.ToString("x2"))));
            Directory.CreateDirectory(directory);
            Write(Path.Combine(directory, AssemblyName), assembly.Value);
            if (symbols.Value is { } pdb)
                Write(Path.Combine(directory, SymbolsName), pdb);

            return Path.Combine(directory, AssemblyName);
        }

        /// <summary>
        /// Writes the assembly into a site's <c>bin</c> folder, if what is there differs. Any change to <c>bin</c>
        /// recycles a running application, so an identical copy is left alone.
        /// </summary>
        public static void DeployTo(string physicalPath, ILogger logger)
        {
            var bin = Path.Combine(physicalPath, "bin");
            Directory.CreateDirectory(bin);

            if (Write(Path.Combine(bin, AssemblyName), assembly.Value))
                logger.LogInformation("Wrote {Assembly} to {Bin}.", AssemblyName, bin);

            if (symbols.Value is { } pdb)
                Write(Path.Combine(bin, SymbolsName), pdb);
        }

        /// <summary>
        /// Writes a file unless it already holds these bytes; through a temporary file, so a reader never sees half of
        /// it. Returns whether it wrote.
        /// </summary>
        static bool Write(string path, byte[] contents)
        {
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(contents))
                return false;

            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, contents);
            try
            {
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(contents))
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

}
