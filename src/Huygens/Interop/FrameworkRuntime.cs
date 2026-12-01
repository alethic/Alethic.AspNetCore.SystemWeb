#if NET

using System;
using System.Runtime.InteropServices;

namespace Huygens.Interop
{

    /// <summary>
    /// Starts the .NET Framework 4 runtime inside this .NET process, through the Framework's own hosting API
    /// (<c>mscoree.dll</c>), and runs a method in its default AppDomain. The COM interfaces are called through their
    /// vtables directly, so .NET's COM interop plays no part.
    /// </summary>
    static unsafe class FrameworkRuntime
    {

        const string Version = "v4.0.30319";

        static readonly Guid CLSID_CLRMetaHost = new("9280188d-0e8e-4867-b30c-7fa83884e8de");
        static readonly Guid IID_ICLRMetaHost = new("d332db9e-b9b3-4125-8207-a14884f53216");
        static readonly Guid IID_ICLRRuntimeInfo = new("bd39d1d2-ba2f-486a-89b0-b4b0cb466891");
        static readonly Guid CLSID_CLRRuntimeHost = new("90f1a06e-7712-4762-86b5-7a5eba6bdb02");
        static readonly Guid IID_ICLRRuntimeHost = new("90f1a06c-7712-4762-86b5-7a5eba6bdb02");

        // PROCESS_MITIGATION_POLICY.ProcessUserShadowStackPolicy
        const int ProcessUserShadowStackPolicy = 15;

        [DllImport("mscoree.dll", ExactSpelling = true)]
        static extern int CLRCreateInstance(Guid* clsid, Guid* riid, IntPtr* instance);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        static extern int GetProcessMitigationPolicy(IntPtr process, int policy, void* buffer, nuint length);

        static IntPtr runtimeHost;

        /// <summary>
        /// Loads and starts the runtime, once per process.
        /// </summary>
        public static void Start()
        {
            if (runtimeHost != IntPtr.Zero)
                return;

            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("System.Web runs only on Windows.");

            CheckShadowStacks();

            IntPtr metaHost, runtimeInfo, host;

            var clsid = CLSID_CLRMetaHost;
            var iid = IID_ICLRMetaHost;
            Check(CLRCreateInstance(&clsid, &iid, &metaHost), "CLRCreateInstance");

            // ICLRMetaHost::GetRuntime is slot 3
            iid = IID_ICLRRuntimeInfo;
            fixed (char* v = Version)
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, Guid*, IntPtr*, int>)VTable(metaHost)[3])(metaHost, v, &iid, &runtimeInfo), "ICLRMetaHost::GetRuntime");

            // ICLRRuntimeInfo::GetInterface is slot 9
            clsid = CLSID_CLRRuntimeHost;
            iid = IID_ICLRRuntimeHost;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, IntPtr*, int>)VTable(runtimeInfo)[9])(runtimeInfo, &clsid, &iid, &host), "ICLRRuntimeInfo::GetInterface");

            // ICLRRuntimeHost::Start is slot 3
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)VTable(host)[3])(host), "ICLRRuntimeHost::Start");

            runtimeHost = host;
        }

        /// <summary>
        /// The .NET Framework runtime's exception handling violates CET hardware shadow stacks: with them on, Windows ends
        /// the process the first time it catches an exception. Fail clearly instead.
        /// </summary>
        static void CheckShadowStacks()
        {
            uint flags = 0;
            if (GetProcessMitigationPolicy(new IntPtr(-1), ProcessUserShadowStackPolicy, &flags, sizeof(uint)) != 0 && (flags & 1) != 0)
                throw new InvalidOperationException(
                    "This process runs with CET hardware shadow stacks, which the .NET Framework runtime that Huygens loads is not compatible with. " +
                    "Set <CetCompat>false</CetCompat> in the application's project file. The Huygens package does this by default; something has set it back.");
        }

        /// <summary>
        /// Runs <c>static int <paramref name="methodName"/>(string)</c> in the default AppDomain and returns its result.
        /// </summary>
        public static int ExecuteInDefaultAppDomain(string assemblyPath, string typeName, string methodName, string argument)
        {
            if (runtimeHost == IntPtr.Zero)
                throw new InvalidOperationException("The .NET Framework runtime is not started.");

            uint result;

            // ICLRRuntimeHost::ExecuteInDefaultAppDomain is slot 11
            fixed (char* a = assemblyPath)
            fixed (char* t = typeName)
            fixed (char* m = methodName)
            fixed (char* g = argument)
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, char*, char*, char*, uint*, int>)VTable(runtimeHost)[11])(runtimeHost, a, t, m, g, &result), "ICLRRuntimeHost::ExecuteInDefaultAppDomain");

            return unchecked((int)result);
        }

        static IntPtr* VTable(IntPtr instance) => *(IntPtr**)instance;

        static void Check(int hr, string what)
        {
            if (hr < 0)
                throw new InvalidOperationException($"{what} failed: 0x{hr:X8}", Marshal.GetExceptionForHR(hr));
        }

    }

}

#endif
