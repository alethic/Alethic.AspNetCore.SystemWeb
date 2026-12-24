using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Serialization;

namespace Alethic.AspNetCore.SystemWeb.Shim.Interop;

/// <summary>
/// Finds the types that a value the host serialized names: as BinaryFormatter finds them by itself, but for two things. It
/// knows .NET 10's core library, whose own name .NET 10 writes for a generic argument such as <see cref="TimeSpan"/> or
/// <see cref="DayOfWeek"/>. And it throws for a type that isn't there, where BinaryFormatter may say nothing: for a value
/// inside a <see cref="System.Collections.Hashtable"/> or a <c>Dictionary&lt;string, object&gt;</c>, it puts an object of
/// its own in the value's place.
/// </summary>
sealed class ValueBinder : SerializationBinder
{

    /// <summary>
    /// The types found so far, by the names of their assembly and their own. BinaryFormatter remembers what it finds by
    /// itself, but asks a binder each time, and for a small value finding its types takes several times as long as the rest.
    /// </summary>
    static readonly ConcurrentDictionary<(string Assembly, string Type), Type> found = new ConcurrentDictionary<(string Assembly, string Type), Type>();

    public override Type BindToType(string assemblyName, string typeName) =>
        found.GetOrAdd((assemblyName, typeName), names => Type.GetType(Assembly.CreateQualifiedName(names.Assembly, names.Type), FindAssembly, typeResolver: null, throwOnError: true));

    /// <summary>
    /// Finds an assembly as BinaryFormatter does: by its full name, then by its simple name, and each time in any version that
    /// the GAC has, if not in the one named. The GAC has .NET Framework's own version of many assemblies of .NET 10's,
    /// <c>System.Net.Primitives</c> say, which <see cref="Assembly.Load(AssemblyName)"/> doesn't find by either name. It is
    /// asked last, to say what is wrong.
    /// </summary>
    static Assembly FindAssembly(AssemblyName name)
    {
        if (name.Name == "System.Private.CoreLib")
            return typeof(object).Assembly;

#pragma warning disable CS0618 // obsolete, as it takes any version there is, which is what is wanted here
        return Assembly.LoadWithPartialName(name.FullName) ?? Assembly.LoadWithPartialName(name.Name) ?? Assembly.Load(name);
#pragma warning restore CS0618
    }

}
