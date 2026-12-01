using System;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Reads the <c>key: value</c> lines the test site's text pages write.
/// </summary>
static class Lines
{

    public static string? Get(string text, string key)
    {
        foreach (var line in text.Split('\n'))
            if (line.StartsWith(key + ": ", StringComparison.Ordinal))
                return line.Substring(key.Length + 2).TrimEnd('\r');

        return null;
    }

}
