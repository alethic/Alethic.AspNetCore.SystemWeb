using System;
using System.Runtime.InteropServices;

namespace Huygens.Interop
{

    // Compiled into both Huygens and Huygens.SystemWeb, so the two sides of the native bridge share one layout. The
    // host allocates both tables in native memory. Every call across the bridge, in either direction, is a plain
    // unmanaged function pointer taking blittable arguments: no COM, no remoting.

    /// <summary>
    /// Process-wide: callbacks into the host, and entry points into the .NET Framework default AppDomain.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    struct NativeBridgeTable
    {

        /// <summary>Host: <c>void (long request, int status, char* reason, int reasonLength, char* headers, int headersLength, byte* body, int bodyLength, int endOfRequest)</c>. Headers are <c>name\0value\0</c> pairs, sent with the first flush only.</summary>
        public IntPtr Flush;

        /// <summary>Host: <c>int (long request)</c>.</summary>
        public IntPtr IsClientConnected;

        /// <summary>Host: <c>int (long request)</c>.</summary>
        public IntPtr CloseConnection;

        /// <summary>Host: <c>int (long hostToken)</c>. An ASP.NET AppDomain is starting to unload; returns the number of calls into it still running.</summary>
        public IntPtr HostStopping;

        /// <summary>Host: <c>void (long hostToken)</c>. An ASP.NET AppDomain is unloading now; nothing will call back from it again.</summary>
        public IntPtr HostUnloaded;

        /// <summary>Host: <c>void (int level, char* message, int length)</c>. The level is a Microsoft.Extensions.Logging <c>LogLevel</c>.</summary>
        public IntPtr Log;

        /// <summary>.NET Framework: <c>int (char* physicalPath, char* virtualPath, NativeHostTable* host)</c>. Creates an ASP.NET AppDomain and fills in its table; returns an HRESULT.</summary>
        public IntPtr CreateHost;

        /// <summary>.NET Framework: <c>void (long hostToken)</c>. Starts unloading an ASP.NET AppDomain; <see cref="HostUnloaded"/> follows once its requests have finished.</summary>
        public IntPtr StopHost;

    }

    /// <summary>
    /// Per ASP.NET AppDomain: entry points that land directly in that AppDomain.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    struct NativeHostTable
    {

        /// <summary>Set by the host before <see cref="NativeBridgeTable.CreateHost"/>; passed back to <see cref="NativeBridgeTable.HostStopping"/>.</summary>
        public long Token;

        /// <summary><c>int (byte* request, int length, long request)</c>: 1 accepted, 0 refused because the AppDomain is unloading, -1 failed.</summary>
        public IntPtr ProcessRequest;

        /// <summary><c>void ()</c>: no more calls will come; ASP.NET may finish unloading the AppDomain.</summary>
        public IntPtr Release;

    }

}
