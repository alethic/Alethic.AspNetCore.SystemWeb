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

    static readonly Assembly self = typeof(OwnAssembly).Assembly;
    static readonly AssemblyName identity = self.GetName();

    /// <summary>
    /// A name that only this build of this assembly goes by, for what System.Web keeps by name to look up later. By its own
    /// name it would find another copy first, if the site's <c>bin</c> has one: earlier versions of the library wrote one
    /// there.
    /// </summary>
    static readonly string alias = $"{identity.Name}.{self.ManifestModule.ModuleVersionId:N}";

    /// <summary>
    /// Answers the current AppDomain's lookups by name for this assembly, remoting's among them, with this assembly.
    /// </summary>
    public static void ResolveByName() => AppDomain.CurrentDomain.AssemblyResolve += (s, e) => Matches(e.Name) ? self : null;

    /// <summary>
    /// One of this assembly's types, under a name that finds this very type, in an AppDomain where
    /// <see cref="ResolveByName"/> has been called.
    /// </summary>
    public static Type ByAlias(Type type) => new AliasedType(type);

    /// <summary>
    /// Whether a requested assembly name is this assembly: its alias, or the same simple name, and the same version and
    /// public key token where the request gives them. Another version of this library in the same process resolves its own.
    /// </summary>
    static bool Matches(string requested)
    {
        try
        {
            var name = new AssemblyName(requested);
            if (string.Equals(name.Name, alias, StringComparison.OrdinalIgnoreCase))
                return true;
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

    sealed class AliasedType(Type type) : TypeDelegator(type)
    {

        public override string AssemblyQualifiedName => $"{FullName}, {alias}";

    }

}
