using System;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Web;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// What hosting an application needs of System.Web, and of the runtime, that they don't make public, by reflection: the
/// .NET Framework 4.8 they are in no longer changes. Throws for a member that isn't there, as nothing can do without it.
/// What only some better knowledge depends on, <see cref="HostingInternals"/> reads instead.
/// </summary>
static class Internals
{

    const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    /// <summary>
    /// A type of System.Web's.
    /// </summary>
    public static Type Type(string name) => typeof(HttpRuntime).Assembly.GetType(name) ?? throw Missing(name);

    public static FieldInfo Field(Type type, string name) => type.GetField(name, Any) ?? throw Missing(type.Name + "." + name);

    public static PropertyInfo Property(Type type, string name) => type.GetProperty(name, Any) ?? throw Missing(type.Name + "." + name);

    public static MethodInfo Method(Type type, string name, params Type[] parameters) => type.GetMethod(name, Any, null, parameters, null) ?? throw Missing(type.Name + "." + name);

    /// <summary>
    /// Calls a method, throwing what it throws.
    /// </summary>
    public static object? Invoke(MethodInfo method, object? target, params object?[] arguments)
    {
        try
        {
            return method.Invoke(target, arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    static Exception Missing(string member) => new MissingMemberException($"This .NET Framework has no {member}, which hosting the application needs.");

}
