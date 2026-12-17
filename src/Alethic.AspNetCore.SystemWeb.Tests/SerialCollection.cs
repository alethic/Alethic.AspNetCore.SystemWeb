using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Tests that run on their own, after the others: ASP.NET AppDomains are created one at a time in a process, so a test
/// that holds a creation open holds up every other test's.
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class SerialCollection
{

}
