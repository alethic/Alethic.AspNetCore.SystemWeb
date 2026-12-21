using System;

using Microsoft.AspNetCore.Http;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// A classic ASP.NET application as the host describes it: its own root, its folder and its options.
/// <c>MapSystemWeb</c> makes one for each mapping. <c>AddSystemWebApplication</c> makes one with a name, from which the
/// keyed service it registers makes the application the first time a mapping asks for it.
/// </summary>
sealed class SystemWebRegistration
{

    readonly string physicalPath;
    readonly Action<SystemWebApplicationOptions>? configure;

    public SystemWebRegistration(string? name, PathString virtualPath, string physicalPath, Action<SystemWebApplicationOptions>? configure)
    {
        Name = name;
        VirtualPath = ToVirtualPath(virtualPath, nameof(virtualPath));
        this.physicalPath = physicalPath;
        this.configure = configure;
    }

    /// <summary>
    /// The name to map the application by, or <c>null</c> for one that <c>MapSystemWeb</c> maps as it describes it.
    /// </summary>
    public string? Name { get; }

    /// <summary>
    /// The application's own root, for example <c>/</c> or <c>/shop</c>.
    /// </summary>
    public string VirtualPath { get; }

    /// <summary>
    /// For the tests, which run the whole suite either way: the <see cref="SystemWebApplicationOptions.Threads"/> an
    /// application has unless the host configures another.
    /// </summary>
    internal static SystemWebThreads DefaultThreads { get; set; }

    /// <summary>
    /// The application's options, as the host configures them.
    /// </summary>
    public SystemWebApplicationOptions CreateOptions()
    {
        var options = new SystemWebApplicationOptions() { PhysicalPath = physicalPath, Threads = DefaultThreads };
        configure?.Invoke(options);

        // once configure has run, as it may set the path
        if (string.IsNullOrWhiteSpace(options.PhysicalPath))
            throw new ArgumentException("The application's physical path is required.", nameof(physicalPath));

        return options;
    }

    /// <summary>
    /// A path as ASP.NET writes a virtual one. Throws for one that ends with a slash, unless it is <c>/</c>, naming
    /// <paramref name="parameter"/>.
    /// </summary>
    public static string ToVirtualPath(PathString path, string parameter)
    {
        var value = path.HasValue ? path.Value! : "/";
        if (!value.StartsWith("/", StringComparison.Ordinal) || (value.Length > 1 && value.EndsWith("/", StringComparison.Ordinal)))
            throw new ArgumentException("The path must start with '/' and, unless it is '/', not end with one.", parameter);

        return value;
    }

}
