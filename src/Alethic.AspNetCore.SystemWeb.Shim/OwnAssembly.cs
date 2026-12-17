using System;
using System.Linq;
using System.Reflection;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// This assembly, which the .NET Framework side loads by path from the <c>systemweb</c> folder beside the application:
/// into the default AppDomain, and into each ASP.NET AppDomain. Neither looks for an assembly there by name, so each
/// answers a lookup by name for this one itself.
/// </summary>
static class OwnAssembly
{

    /// <summary>
    /// Answers the current AppDomain's lookups by name for this assembly, remoting's among them, with this assembly.
    /// </summary>
    public static void ResolveByName()
    {
        var self = typeof(OwnAssembly).Assembly;
        var identity = self.GetName();
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) => Matches(e.Name, identity) ? self : null;
    }

    /// <summary>
    /// Whether a requested assembly name is this assembly: the same simple name, and the same version and public key
    /// token where the request gives them. Another version of this library in the same process resolves its own.
    /// </summary>
    static bool Matches(string requested, AssemblyName identity)
    {
        try
        {
            var name = new AssemblyName(requested);
            if (!string.Equals(name.Name, identity.Name, StringComparison.OrdinalIgnoreCase))
                return false;
            if (name.Version != null && name.Version != identity.Version)
                return false;

            var token = name.GetPublicKeyToken();
            return token == null || token.SequenceEqual(identity.GetPublicKeyToken() ?? Array.Empty<byte>());
        }
        catch
        {
            return false;
        }
    }

}
