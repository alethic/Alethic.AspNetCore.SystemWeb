using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

#if !NET
using System.Runtime.Remoting.Messaging;
#endif

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// What the code that hands ASP.NET a request finds of its thread, for the tests to compare before and after each such call:
/// a call is to leave the thread as it found it, as the .NET Framework side's <c>ApplicationThread</c> sees to. On .NET 10
/// that code sees what Windows keeps of the thread, and .NET 10's own view of it; on .NET Framework it shares the runtime,
/// and its view of the thread, with ASP.NET.
/// </summary>
/// <remarks>
/// It reads nothing that reading would change but <c>Thread.CurrentPrincipal</c>, which on .NET Framework keeps the
/// AppDomain's in the logical call context once read; and never <c>HttpContext.Current</c>, which in the default AppDomain
/// would start System.Web there.
/// </remarks>
sealed class ThreadSnapshot
{

    const int TOKEN_QUERY = 0x0008;
    const int TokenStatistics = 10;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern int GetThreadPriority(IntPtr thread);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern int GetThreadLocale();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    static extern bool OpenThreadToken(IntPtr thread, int access, bool openAsSelf, out IntPtr token);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    static extern bool GetTokenInformation(IntPtr token, int informationClass, out TokenStatisticsInformation information, int length, out int returned);

    /// <summary>
    /// <c>TOKEN_STATISTICS</c>, its <c>LUID</c>s as <c>long</c>s, which keep its layout.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    struct TokenStatisticsInformation
    {

        public long TokenId;
        public long AuthenticationId;
        public long ExpirationTime;
        public int TokenType;
        public int ImpersonationLevel;
        public int DynamicCharged;
        public int DynamicAvailable;
        public int GroupCount;
        public int PrivilegeCount;
        public long ModifiedId;

    }

    /// <summary>
    /// One thing about the thread: compared by value, or as the object it is, which the snapshot holds.
    /// </summary>
    readonly struct Field
    {

        public Field(string name, object? value, bool isObject)
        {
            Name = name;
            Value = value;
            IsObject = isObject;
        }

        public string Name { get; }

        public object? Value { get; }

        public bool IsObject { get; }

        public bool Matches(Field other) => IsObject ? ReferenceEquals(Value, other.Value) : Equals(Value, other.Value);

        public override string ToString() => Value switch
        {
            null => "none",
            Failed failed => failed.ToString(),
            _ when IsObject => Value.GetType().FullName ?? "?",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => Value.ToString() ?? "?",
        };

    }

    /// <summary>
    /// A field that could not be read, which no other equals.
    /// </summary>
    sealed class Failed
    {

        readonly Exception exception;

        public Failed(Exception exception)
        {
            this.exception = exception;
        }

        public override string ToString() => $"({exception.GetType().Name})";

    }

    readonly Field[] fields;

    ThreadSnapshot(Field[] fields)
    {
        this.fields = fields;
    }

    /// <summary>
    /// Whether the thread is compared before and after every call that hands ASP.NET a request, and what a call leaves changed
    /// logged at Error: for the tests, which set it for the whole run. Never set otherwise. The call that starts an
    /// application isn't compared, as reading <c>Thread.CurrentPrincipal</c> there could change what its start-up code sees.
    /// </summary>
    public static bool CompareEveryCall { get; set; }

    /// <summary>
    /// The current thread's, to compare after a call, if every call is compared; <c>null</c> otherwise. Throws nothing.
    /// </summary>
    public static ThreadSnapshot? TakeForCall() => CompareEveryCall ? Take() : null;

    /// <summary>
    /// The current thread's. Throws nothing.
    /// </summary>
    public static ThreadSnapshot Take()
    {
        var thread = Thread.CurrentThread;
        return new ThreadSnapshot(
        [
            Read("priority", () => GetThreadPriority(GetCurrentThread())),
            Read("locale", () => GetThreadLocale()),
            Read("impersonating", ReadToken),
            Read("name", () => thread.Name),
            Read("managed priority", () => thread.Priority),
            Read("background", () => thread.IsBackground),
            Read("culture", () => thread.CurrentCulture.Name),
            Read("UI culture", () => thread.CurrentUICulture.Name),
            Read("synchronization context", () => SynchronizationContext.Current, isObject: true),
            Read("flow suppressed", () => ExecutionContext.IsFlowSuppressed()),
#if !NET
            Read("principal", () => Thread.CurrentPrincipal, isObject: true),
            Read("host context", () => CallContext.HostContext, isObject: true),
#endif
        ]);
    }

    /// <summary>
    /// What differs in <paramref name="now"/>, as <c>name: before -> now</c> each, or <c>null</c> if nothing does. Throws
    /// nothing.
    /// </summary>
    public string? ChangesIn(ThreadSnapshot now)
    {
        try
        {
            StringBuilder? changes = null;
            for (var i = 0; i < fields.Length; i++)
            {
                if (fields[i].Matches(now.fields[i]))
                    continue;

                changes = changes == null ? new StringBuilder() : changes.Append("; ");
                changes.Append(fields[i].Name).Append(": ").Append(fields[i]).Append(" -> ").Append(now.fields[i]);
            }

            return changes?.ToString();
        }
        catch (Exception e)
        {
            return $"comparing failed: {e.GetType().Name}";
        }
    }

    static Field Read(string name, Func<object?> read, bool isObject = false)
    {
        try
        {
            return new Field(name, read(), isObject);
        }
        catch (Exception e)
        {
            return new Field(name, new Failed(e), isObject: true);
        }
    }

    /// <summary>
    /// Whom the thread impersonates: <c>null</c> for nobody, or the logon session and the level, the same for any token of
    /// theirs, which the thread may well be given back another of.
    /// </summary>
    static string? ReadToken()
    {
        if (!OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, true, out var token))
            return null;

        try
        {
            if (!GetTokenInformation(token, TokenStatistics, out var statistics, Marshal.SizeOf<TokenStatisticsInformation>(), out _))
                return "somebody";

            return $"logon {statistics.AuthenticationId:x}, level {statistics.ImpersonationLevel}";
        }
        finally
        {
            CloseHandle(token);
        }
    }

}
