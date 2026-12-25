using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Compiles .NET Framework assemblies for a site's <c>bin</c>, with the compiler that comes with .NET Framework, which
/// ASP.NET compiles pages with.
/// </summary>
static class Compiler
{

    static readonly string Csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");

    /// <summary>
    /// Compiles <paramref name="source"/>, against <paramref name="references"/>, to <paramref name="name"/><c>.dll</c> in a
    /// folder of its own below <paramref name="folder"/>, and returns the file.
    /// </summary>
    public static string Compile(string folder, string below, string name, string source, params string[] references)
    {
        folder = Path.Combine(folder, below);
        Directory.CreateDirectory(folder);
        var code = Path.Combine(folder, name + ".cs");
        var dll = Path.Combine(folder, name + ".dll");
        File.WriteAllText(code, source);

        var arguments = $"/nologo /target:library \"/out:{dll}\" {string.Concat(references.Select(reference => $"\"/reference:{reference}\" "))}\"{code}\"";
        using var process = Process.Start(new ProcessStartInfo(Csc, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Compiling {name} failed: {output}");

        return dll;
    }

}
