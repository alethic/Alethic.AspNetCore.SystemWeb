using System;

using Huygens.Interop;

namespace Huygens.SystemWeb.Interop
{

    /// <summary>
    /// The host's callbacks, called through their function pointers. Statics are per AppDomain, so the default
    /// AppDomain and each ASP.NET AppDomain read their own copy out of the same table.
    /// </summary>
    /// <remarks>
    /// Not through <c>Marshal.GetDelegateForFunctionPointer</c>: when the host is itself .NET Framework, the pointers
    /// were made by <c>Marshal.GetFunctionPointerForDelegate</c> in the same runtime, and .NET Framework then hands back
    /// the host's original delegate, of the host's delegate type, instead of making one of the type asked for.
    /// </remarks>
    static unsafe class HostCallbacks
    {

        public const int Debug = 1;
        public const int Information = 2;
        public const int Warning = 3;
        public const int Error = 4;

        static IntPtr flush;
        static IntPtr isClientConnected;
        static IntPtr closeConnection;
        static IntPtr hostStopping;
        static IntPtr hostUnloaded;
        static IntPtr log;

        /// <summary>
        /// Reads the callbacks out of the bridge table, for this AppDomain.
        /// </summary>
        public static void Initialize(NativeBridgeTable* bridge)
        {
            flush = bridge->Flush;
            isClientConnected = bridge->IsClientConnected;
            closeConnection = bridge->CloseConnection;
            hostStopping = bridge->HostStopping;
            hostUnloaded = bridge->HostUnloaded;
            log = bridge->Log;
        }

        public static void Flush(long request, int statusCode, char* reason, int reasonLength, char* headers, int headersLength, byte* body, int bodyLength, bool endOfRequest) =>
            ((delegate* unmanaged[Stdcall]<long, int, char*, int, char*, int, byte*, int, int, void>)flush)(request, statusCode, reason, reasonLength, headers, headersLength, body, bodyLength, endOfRequest ? 1 : 0);

        public static bool IsClientConnected(long request) => ((delegate* unmanaged[Stdcall]<long, int>)isClientConnected)(request) != 0;

        public static void CloseConnection(long request) => ((delegate* unmanaged[Stdcall]<long, int>)closeConnection)(request);

        public static int HostStopping(long token) => ((delegate* unmanaged[Stdcall]<long, int>)hostStopping)(token);

        public static void HostUnloaded(long token) => ((delegate* unmanaged[Stdcall]<long, void>)hostUnloaded)(token);

        /// <summary>
        /// Logs through the host's logger; to standard error before the bridge is up.
        /// </summary>
        public static void Log(int level, string message)
        {
            if (log == IntPtr.Zero)
            {
                Console.Error.WriteLine(message);
                return;
            }

            fixed (char* p = message)
                ((delegate* unmanaged[Stdcall]<int, char*, int, void>)log)(level, p, message.Length);
        }

    }

}
