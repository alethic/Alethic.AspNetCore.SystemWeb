using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;

namespace Alethic.AspNetCore.SystemWeb.Shim.Interop;

/// <summary>
/// Finds the types that a value the host serialized names: the ones BinaryFormatter finds by itself, but for two things. It
/// knows .NET 10's core library, whose own name .NET 10 writes for a generic argument such as <see cref="TimeSpan"/> or
/// <see cref="DayOfWeek"/>. And it throws for a type that isn't there, or can't load, where BinaryFormatter may say nothing.
/// For a value inside a <see cref="System.Collections.Hashtable"/> or a <c>Dictionary&lt;string, object&gt;</c>, it puts an
/// object of its own in the value's place. For a nested type that can't load, it makes an object of the class around it.
/// </summary>
sealed class ValueBinder : SerializationBinder
{

    /// <summary>
    /// The types found so far, by the names of their assembly and their own. BinaryFormatter remembers what it finds by
    /// itself, but asks a binder each time, and finding a type takes many times as long as reading a small value.
    /// </summary>
    static readonly ConcurrentDictionary<(string Assembly, string Type), Type> found = new ConcurrentDictionary<(string Assembly, string Type), Type>();

    public override Type BindToType(string assemblyName, string typeName) =>
        found.GetOrAdd((assemblyName, typeName), names => Find(names.Assembly, names.Type.Replace("System.Private.CoreLib, ", "mscorlib, ")));

    /// <summary>
    /// Has BinaryFormatter find a type, by reading an empty array of it. Asked for the type from here, .NET Framework may give
    /// another: what it finds depends on which assembly asks, and this one is loaded by its path. Such an assembly gets a copy
    /// that the application has loaded by path, a plug-in's say, before the one in <c>bin</c>, which the application's own code
    /// uses.
    /// </summary>
    static Type Find(string assembly, string type)
    {
        using var stream = new MemoryStream();
        new BinaryFormatter { Binder = new Naming(assembly, type) }.Serialize(stream, new Item[0]);
        stream.Position = 0;

        try
        {
            // the class around a nested type, if that can't load: a type's full name has a plus for each class it is nested in,
            // and one for each that its generic arguments are
            var found = new BinaryFormatter().Deserialize(stream).GetType().GetElementType();
            if (found.FullName.Count(c => c == '+') == type.Count(c => c == '+'))
                return found;
        }
        catch (Exception)
        {
            // the loader says why, below
        }

        // BinaryFormatter doesn't say why, but the loader does, if it can't find the type either. It is asked for any version of
        // a library first, as BinaryFormatter takes them. As that asks from here, it may find the type in a copy loaded by path:
        // so then the framework asks, which finds no such copy, but wants the very versions named. What that finds is the type:
        // a nested one that couldn't load before may do so now, as the application can find the library that was missing, but
        // BinaryFormatter remembers the class around it
        var name = Assembly.CreateQualifiedName(assembly, type);
        Type.GetType(name, FindAssembly, typeResolver: null, throwOnError: true);
        return Type.GetType(name, Assembly.Load, typeResolver: null, throwOnError: true);
    }

    /// <summary>
    /// Finds an assembly in any version, as BinaryFormatter does: by its full name, then by its simple name.
    /// <see cref="Assembly.Load(AssemblyName)"/> is asked last, to say what is wrong if there is none.
    /// </summary>
    static Assembly FindAssembly(AssemblyName name)
    {
#pragma warning disable CS0618 // obsolete, as it takes any version there is, which is what is wanted here
        return Assembly.LoadWithPartialName(name.FullName) ?? Assembly.LoadWithPartialName(name.Name) ?? Assembly.Load(name);
#pragma warning restore CS0618
    }

    /// <summary>
    /// What the empty array would hold.
    /// </summary>
    [Serializable]
    sealed class Item
    {

    }

    /// <summary>
    /// Has BinaryFormatter write the array under the names of the type to find.
    /// </summary>
    sealed class Naming(string assembly, string type) : SerializationBinder
    {

        public override void BindToName(Type serializedType, out string assemblyName, out string typeName)
        {
            assemblyName = assembly;
            typeName = type;
        }

        public override Type BindToType(string assemblyName, string typeName) => throw new NotSupportedException();

    }

}
