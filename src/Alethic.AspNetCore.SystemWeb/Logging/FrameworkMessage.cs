using System;
using System.Collections;
using System.Collections.Generic;

namespace Alethic.AspNetCore.SystemWeb.Logging;

/// <summary>
/// A line of the .NET Framework side's, as the host logs it: its text, as <c>{Message}</c>, and as named values that a
/// structured log keeps, the host's token of the AppDomain it is about, and that AppDomain's application, as the host side's
/// own lines name them.
/// </summary>
sealed class FrameworkMessage : IReadOnlyList<KeyValuePair<string, object?>>
{

    /// <summary>
    /// The text of a line, for the logger to write.
    /// </summary>
    public static readonly Func<FrameworkMessage, Exception?, string> Format = (message, _) => message.text;

    readonly string text;
    readonly KeyValuePair<string, object?>[] values;

    /// <param name="text">The line.</param>
    /// <param name="token">The host's token of the AppDomain the line is about, or 0.</param>
    /// <param name="application">The application that AppDomain serves, if it is known.</param>
    public FrameworkMessage(string text, long token, SystemWebApplication? application)
    {
        this.text = text;
        var values = new List<KeyValuePair<string, object?>>(6) { new("Message", text) };
        if (token != 0)
            values.Add(new("Token", token));

        if (application != null)
        {
            values.Add(new("VirtualPath", application.VirtualPath));
            values.Add(new("PhysicalPath", application.PhysicalPath));
            values.Add(new("AppId", application.AppId));
        }

        // as Microsoft.Extensions.Logging's own lines have it, last
        values.Add(new("{OriginalFormat}", "{Message}"));
        this.values = values.ToArray();
    }

    public int Count => values.Length;

    public KeyValuePair<string, object?> this[int index] => values[index];

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => ((IEnumerable<KeyValuePair<string, object?>>)values).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() => text;

}
