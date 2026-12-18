using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;

using Xunit;
using Xunit.v3;

[assembly: Alethic.AspNetCore.SystemWeb.Tests.FailOnUnexpectedErrors]

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Fails a test if a host it disposed logged an error, or worse, that the test did not expect: see
/// <see cref="LogCapture.Unexpected"/>. It does so after the test, so a test that fails anyway still says why. A host
/// disposed outside a test's body, a fixture's say, fails its disposal instead.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class FailOnUnexpectedErrorsAttribute : BeforeAfterTestAttribute
{

    // by test, what its hosts logged that it did not expect
    static readonly ConcurrentDictionary<string, ConcurrentQueue<string>> found = new ConcurrentDictionary<string, ConcurrentQueue<string>>();

    /// <summary>
    /// Has the test that runs fail once it has ended, if <paramref name="unexpected"/> has anything in it; or, outside a test's
    /// body, throws at once.
    /// </summary>
    public static void Report(string[] unexpected)
    {
        if (unexpected.Length == 0)
            return;

        var context = TestContext.Current;
        if (context.Test is { } test && context.TestStatus == TestEngineStatus.Running)
        {
            var errors = found.GetOrAdd(test.UniqueID, _ => new ConcurrentQueue<string>());
            foreach (var error in unexpected)
                errors.Enqueue(error);

            return;
        }

        throw new InvalidOperationException(Describe(unexpected));
    }

    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (found.TryRemove(test.UniqueID, out var errors) && !errors.IsEmpty)
            Assert.Fail(Describe(errors.ToArray()));
    }

    static string Describe(string[] errors) => "A host logged what the test did not expect:" + string.Concat(errors.Select(e => Environment.NewLine + e));

}
