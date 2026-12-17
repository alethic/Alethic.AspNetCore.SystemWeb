using System;
using System.Collections.Generic;
using System.Globalization;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// The app IDs of the process's applications. ASP.NET runs each AppDomain of an application under its app ID, and keeps
/// the application's compiled output in Temporary ASP.NET Files by it. So, as under IIS, an application keeps one ID
/// for every AppDomain it has, and gets the same one in the next process: <c>SystemWeb/</c>, a hash of the folder, and
/// the virtual path, as in <c>SystemWeb/3f2a9c1e/legacy</c>, and ignoring case, as Windows paths and IIS virtual paths
/// do. Never <c>/LM/...</c>, which WCF reads as hosted in IIS.
/// </summary>
static class AppIds
{

    static readonly HashSet<string> taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Takes the ID of an application until <see cref="Release"/>. A second application on the same folder and virtual
    /// path at the same time, which under the same ID would share the first's AppDomains, gets the ID with a number
    /// after the hash, <c>SystemWeb/3f2a9c1e-2/legacy</c>; the third, <c>-3</c>; and so on.
    /// </summary>
    /// <param name="physicalPath">The application's folder, a full path.</param>
    /// <param name="virtualPath">The application's virtual path.</param>
    public static string Take(string physicalPath, string virtualPath)
    {
        lock (taken)
        {
            for (var n = 1; ; n++)
            {
                var id = Make(physicalPath, virtualPath, n);
                if (taken.Add(id))
                    return id;
            }
        }
    }

    /// <summary>
    /// Gives back an ID: the application has stopped, or never started. An application that takes it next shares it
    /// with any AppDomain of the last one still going.
    /// </summary>
    public static void Release(string id)
    {
        lock (taken)
            taken.Remove(id);
    }

    /// <summary>
    /// The <paramref name="n"/>th ID of an application.
    /// </summary>
    static string Make(string physicalPath, string virtualPath, int n)
    {
        var hash = Hash(physicalPath.TrimEnd('\\').ToUpperInvariant()).ToString("x8", CultureInfo.InvariantCulture);
        var number = n == 1 ? "" : "-" + n.ToString(CultureInfo.InvariantCulture);
        var path = virtualPath == "/" ? "" : virtualPath.ToLowerInvariant();
        return "SystemWeb/" + hash + number + path;
    }

    /// <summary>
    /// FNV-1a over the UTF-16 code units of <paramref name="s"/>: the same in every process and on every runtime, as
    /// <see cref="string.GetHashCode()"/> is not on .NET 10.
    /// </summary>
    static uint Hash(string s)
    {
        var hash = 2166136261u;
        foreach (var c in s)
        {
            hash = (hash ^ (byte)c) * 16777619u;
            hash = (hash ^ (byte)(c >> 8)) * 16777619u;
        }

        return hash;
    }

}
