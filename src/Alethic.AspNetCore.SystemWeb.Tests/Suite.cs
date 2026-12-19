using Alethic.AspNetCore.SystemWeb.Interop;

using Xunit;

[assembly: AssemblyFixture(typeof(Alethic.AspNetCore.SystemWeb.Tests.Suite))]

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What every test runs with, set up once before the first: every call that hands ASP.NET a request is to leave its thread
/// as it found it, or the host logs an error, which fails the test whose host it is. See
/// <see cref="ThreadSnapshot.CompareEveryCall"/>.
/// </summary>
public sealed class Suite
{

    public Suite()
    {
        ThreadSnapshot.CompareEveryCall = true;
    }

}
