using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace DataForge.Classroom {
    internal static class StationSetup {
        [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern IntPtr OpenSCManager(string machine, string database, uint access);
        [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern IntPtr OpenService(IntPtr manager, string service, uint access);
        [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern bool ChangeServiceConfig2(IntPtr service, uint type, ref uint value);
        [DllImport("advapi32.dll")]
        private static extern bool CloseServiceHandle(IntPtr handle);

        private static bool ConfigureDeviceService(string installation) {
            // Avoid launching legacy service/tray code if Windows Installer deferred a locked file until reboot.
            var expected = typeof(StationSetup).Assembly.GetName().Version;
            if (AssemblyName.GetAssemblyName(Path.Combine(installation, "Station.exe")).Version != expected) return false;
            const uint connect = 1, changeConfig = 2, serviceSidInfo = 5;
            uint unrestricted = 1;
            IntPtr manager = OpenSCManager(null, null, connect);
            if (manager == IntPtr.Zero) return false;
            try {
                IntPtr service = OpenService(manager, ClassroomWindowsService.Id, changeConfig);
                if (service == IntPtr.Zero) return false;
                try { return ChangeServiceConfig2(service, serviceSidInfo, ref unrestricted); }
                finally { CloseServiceHandle(service); }
            } finally { CloseServiceHandle(manager); }
        }

        private static int Main(string[] args) {
            if (args.Length != 1 || !WindowsIdentity.GetCurrent().IsSystem) return 1;
            try {
                string installation = Path.GetDirectoryName(typeof(StationSetup).Assembly.Location);
                if (!Inventory.ProtectedDirectoryChain(installation)) return 1;
                switch (args[0]) {
                    case "policy-restore-for-install": return PolicyHost.InstallerRestore();
                    case "policy-configure-device-service": return ConfigureDeviceService(installation) ? 0 : 1;
                    case "policy-restrict-existing-identity":
                        Station.RestrictIdentityAcl();
                        return 0;
                    default: return 1;
                }
            } catch (Exception) { return 1; }
        }
    }
}
