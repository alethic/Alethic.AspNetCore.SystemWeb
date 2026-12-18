using System;
using System.Linq;
using System.Reflection;

using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The tests run on what a host that references only the library gets.
/// </summary>
public class PackageVersionTests
{

    /// <summary>
    /// Each Microsoft.Extensions assembly the library is built against is the version the tests load. A package of the
    /// tests' own that brought a newer one would replace it, as the host's own packages may, and a test that passed would
    /// then say nothing of the version a host gets from the library alone.
    /// </summary>
    [Fact]
    public void TestsRunOnTheMicrosoftExtensionsTheLibraryBrings()
    {
        var references = typeof(SystemWebServiceCollectionExtensions).Assembly.GetReferencedAssemblies()
            .Where(a => a.Name!.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal))
            .ToList();
        Assert.Contains(references, a => a.Name == "Microsoft.Extensions.DependencyInjection.Abstractions");

        var newer = references
            .Select(a => (a.Name, Built: a.Version, Loaded: Assembly.Load(a).GetName().Version))
            .Where(a => a.Loaded != a.Built)
            .Select(a => $"{a.Name} {a.Loaded}, built against {a.Built}");
        Assert.Empty(newer);
    }

}
