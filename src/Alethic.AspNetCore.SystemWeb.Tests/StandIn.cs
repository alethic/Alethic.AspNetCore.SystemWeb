#if !NET

using System;
using System.Runtime.Serialization;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Stands in for a value that a test can't make: BinaryFormatter writes it under the names of that value's type and assembly,
/// with its fields, and the application's AppDomain reads it as it would the value itself. Given the names that a .NET 10
/// host writes, it is byte for byte what BinaryFormatter writes there, where the tests don't turn it on.
/// </summary>
[Serializable]
sealed class StandIn : ISerializable
{

    readonly string type;
    readonly string assembly;
    readonly (string Name, object Value)[] fields;

    public StandIn(string type, string assembly, params (string Name, object Value)[] fields)
    {
        this.type = type;
        this.assembly = assembly;
        this.fields = fields;
    }

    /// <summary>
    /// A list of <paramref name="items"/> from a .NET 10 host, of a type that .NET 10 writes under its core library's own name.
    /// </summary>
    public static StandIn ListFromNet10<T>(params T[] items) =>
        new StandIn($"System.Collections.Generic.List`1[[{typeof(T)}, System.Private.CoreLib, Version=10.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]", typeof(object).Assembly.FullName, ("_items", items), ("_size", items.Length), ("_version", items.Length));

    public void GetObjectData(SerializationInfo info, StreamingContext context)
    {
        info.FullTypeName = type;
        info.AssemblyName = assembly;
        foreach (var (name, value) in fields)
            info.AddValue(name, value);
    }

}

#endif
