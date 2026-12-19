using System;

namespace Alethic.AspNetCore.SystemWeb.Logging;

/// <summary>
/// An exception of the .NET Framework side's, as the host's log has it: the text of the exception there, which
/// <see cref="ToString"/> gives as it is, with the original's type, message, stack and inner exceptions. Thrown nowhere: a
/// line of that side's that reports an exception carries one as its exception, so that a log shows it as one.
/// </summary>
sealed class FrameworkException : Exception
{

    readonly string text;

    /// <param name="text">The exception's <c>ToString()</c> on the .NET Framework side.</param>
    public FrameworkException(string text) :
        base(FirstLine(text))
    {
        this.text = text;
    }

    public override string ToString() => text;

    /// <summary>
    /// The first line of the text, which has the original's type and message.
    /// </summary>
    static string FirstLine(string text)
    {
        var end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text.Substring(0, end);
    }

}
