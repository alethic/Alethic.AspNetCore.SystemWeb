namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// The ways the .NET Framework side hosts an application, one of which <see cref="NativeBridgeTable.CreateHost"/> is
/// given.
/// </summary>
/// <remarks>
/// Compiled into both Alethic.AspNetCore.SystemWeb and Alethic.AspNetCore.SystemWeb.Shim, so the two sides of the native bridge share its values. It
/// crosses as an <c>int</c>.
/// </remarks>
enum HostingMode
{

    /// <summary>
    /// In an AppDomain ASP.NET creates for the application, and unloads when the application's files change, as under
    /// IIS.
    /// </summary>
    External = 0,

    /// <summary>
    /// In an AppDomain ASP.NET creates for the application, where, once it is up, ASP.NET ignores changes to the
    /// application's files.
    /// </summary>
    ExternalUnwatched = 1,

    /// <summary>
    /// In an AppDomain ASP.NET creates for the application, and unloads as for <see cref="External"/>, but first asks the
    /// host (<see cref="NativeBridgeTable.HostLeaving"/>), which may have it serve on until another has taken over.
    /// </summary>
    ExternalOverlapped = 2,

    /// <summary>
    /// In the default AppDomain itself, which is a .NET Framework host's own, once per process. ASP.NET watches no files
    /// there. For .NET Framework hosts only.
    /// </summary>
    Integrated = 3,

}
