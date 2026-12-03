using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;
using Microsoft.Win32;

namespace DataForge.Classroom {
    public sealed class PolicySettings {
        public string studentSid { get; set; }
        public bool startAppIdentity { get; set; }
        public PortableApp[] portable { get; set; }
        public string generation { get; set; }
        public bool recoveryRequired { get; set; }
    }

    public sealed class AppliedPolicy {
        public string sid { get; set; }
        public string binding { get; set; }
    }

    public sealed class LocalPolicyStatus {
        public string apps { get; set; }
        public string web { get; set; }
        public string detail { get; set; }
    }

    internal static class StudentAccount {
        [DllImport("Netapi32.dll", CharSet=CharSet.Unicode)]
        private static extern int NetUserGetLocalGroups(string server, string user, int level, int flags,
            out IntPtr groups, int maximum, out int entries, out int total);
        [DllImport("Netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr pointer);

        private static string GroupName(WellKnownSidType type) {
            try {
                var account = (NTAccount)new SecurityIdentifier(type, null).Translate(typeof(NTAccount));
                return account.Value.Substring(account.Value.LastIndexOf('\\') + 1);
            } catch (IdentityNotMappedException) { return null; }
        }

        internal static string Name(string sid) {
            if (String.IsNullOrWhiteSpace(sid)) return null;
            try {
                var securityId = new SecurityIdentifier(sid);
                int relativeId;
                if (!securityId.IsAccountSid() || !Int32.TryParse(sid.Substring(sid.LastIndexOf('-') + 1), out relativeId) || relativeId < 1000)
                    return null;
                string account = ((NTAccount)securityId.Translate(typeof(NTAccount))).Value;
                string machine = Environment.MachineName + "\\";
                return account.StartsWith(machine, StringComparison.OrdinalIgnoreCase) ? account.Substring(machine.Length) : null;
            } catch (IdentityNotMappedException) { return null; }
            catch (ArgumentException) { return null; }
        }

        internal static bool IsStandard(string sid) {
            string name = Name(sid);
            if (name == null) return false;
            IntPtr buffer;
            int entries, total;
            int result = NetUserGetLocalGroups(null, name, 0, 1, out buffer, -1, out entries, out total);
            try {
                if (result != 0 || entries != total || entries > 10000) return false;
                var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < entries; i++) groups.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * IntPtr.Size)));
                string users = GroupName(WellKnownSidType.BuiltinUsersSid), admins = GroupName(WellKnownSidType.BuiltinAdministratorsSid);
                if (users == null || admins == null || !groups.Contains(users) || groups.Contains(admins)) return false;
                foreach (var type in new[] { WellKnownSidType.BuiltinPowerUsersSid,
                        WellKnownSidType.BuiltinAccountOperatorsSid, WellKnownSidType.BuiltinSystemOperatorsSid,
                        WellKnownSidType.BuiltinPrintOperatorsSid, WellKnownSidType.BuiltinBackupOperatorsSid }) {
                    string group = GroupName(type);
                    if (group != null && groups.Contains(group)) return false;
                }
                return true;
            } finally { if (buffer != IntPtr.Zero) NetApiBufferFree(buffer); }
        }

        internal static string Resolve(string input) {
            string name = input.Trim();
            if (name.Length == 0 || name.Length > 256 || name.IndexOf('\\') >= 0 || name.IndexOf('@') >= 0)
                throw new ArgumentException("请输入本机标准学生账户的用户名。");
            string sid;
            try { sid = ((SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier))).Value; }
            catch (IdentityNotMappedException) { throw new ArgumentException("找不到这个本机 Windows 账户。"); }
            if (!IsStandard(sid)) throw new ArgumentException("请选择属于本机 Users 组的标准学生账户。");
            return sid;
        }

        internal static bool HiveLoaded(string sid) {
            if (sid == null) return false;
            using (var hive = Registry.Users.OpenSubKey(sid)) return hive != null;
        }
    }

    internal sealed class PolicyHost : ServiceBase {
        internal const string Id = "DataForgeClassroomPolicy";
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private volatile bool stopping;
        private Thread worker;
        private AppInventory inventory;
        private string generation, scan, observedSid, observedBinding, observedRequest;
        private bool wasLoaded;
        private DateTime nextScan, nextApply;

        internal PolicyHost() {
            ServiceName = Id;
            CanHandleSessionChangeEvent = true;
            CanShutdown = true;
        }

        protected override void OnStart(string[] args) {
            stopping = false;
            worker = new Thread(Run) { IsBackground=true };
            worker.Start();
        }

        protected override void OnSessionChange(SessionChangeDescription change) { wake.Set(); }
        protected override void OnShutdown() {
            stopping = true;
            wake.Set();
            if (worker != null) worker.Join(12000);
        }
        protected override void OnStop() {
            stopping = true;
            wake.Set();
            if (worker != null)
                while (!worker.Join(2500)) RequestAdditionalTime(10000);
        }

        internal static PolicySettings Settings() {
            return PolicyStore.Read<PolicySettings>("Settings") ?? new PolicySettings {portable=new PortableApp[0]};
        }

        internal static T Locked<T>(Func<string,T> task) {
            string installation = Path.GetDirectoryName(typeof(Station).Assembly.Location);
            if (!Inventory.ProtectedDirectoryChain(installation))
                throw new IOException("DataForge 安装目录的权限不安全，请修复安装。");
            string state = Path.Combine(installation, "Policy State");
            var security = new DirectorySecurity();
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            security.SetOwner(administrators);
            security.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { administrators, system })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(state, security);
            if (!Inventory.ProtectedDirectory(state, false))
                throw new IOException("DataForge 策略存储目录的权限不安全。");
            string lockPath = Path.Combine(state, "host.lock");
            if (File.Exists(lockPath) && (File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("DataForge 策略存储目录包含重定向。");
            var deadline = DateTime.UtcNow.AddSeconds(4);
            FileStream handle;
            while (true) {
                try { handle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); break; }
                catch (IOException) { if (DateTime.UtcNow >= deadline) throw; Thread.Sleep(150); }
            }
            using (handle) {
                PolicyStore.Initialize();
                return task(state);
            }
        }

        private static bool Restored(PolicyResult result) {
            return result.RestorationComplete;
        }

        private static PolicyResult RestoreOwned(string state) {
            var owned = PolicyStore.Read<AppliedPolicy>("Applied");
            if (owned == null || String.IsNullOrEmpty(owned.sid))
                return new PolicyResult { AppsStatus="UNMANAGED", WebStatus="UNMANAGED", RestorationComplete=true };
            var restored = PolicyEngine.Restore(owned.sid, state);
            if (Restored(restored)) PolicyStore.Write("Applied", null);
            return restored;
        }

        internal static void RequireRestore(string state) {
            var restored = RestoreOwned(state);
            WriteReport(null, null, restored);
            string message = RecordRestoration(state, restored);
            if (message != null) throw new InvalidOperationException(message);
        }

        private static string RecordRestoration(string state, PolicyResult result) {
            string path = Path.Combine(state, "last-restore.txt");
            if (Restored(result)) {
                File.Delete(path);
                return null;
            }
            string guidance = result.WebStatus == "PENDING" || result.WebStatus == "PARTIAL"
                ? "请让原学生账户登录，再在本机策略管理界面重试。"
                : "请在本机策略管理界面检查 Windows 的恢复状态。";
            string message = "策略恢复尚未完成。" + guidance + " " + (result.Detail ?? SafeDetail(result));
            File.WriteAllText(path, message);
            return message;
        }

        private static bool InstallerCanWait(PolicyResult result) {
            return (result.AppsStatus == "PENDING" || result.AppsStatus == "CONFIGURED") &&
                (result.WebStatus == "APPLIED" || result.WebStatus == "UNMANAGED" || result.WebStatus == "CONFLICT");
        }

        internal static void SaveSettings(string studentSid, bool startAppIdentity, PortableApp[] portable) {
            Locked(state => {
                if (StudentAccount.IsStandard(studentSid) == false) throw new ArgumentException("请选择本机标准学生账户。");
                var current = Settings();
                if (current.studentSid != studentSid) RequireRestore(state);
                PolicyStore.Write("Settings", new PolicySettings {studentSid=studentSid,startAppIdentity=startAppIdentity,
                    portable=portable,generation=Guid.NewGuid().ToString("D")});
                return 0;
            });
        }

        internal static void Refresh() {
            Locked(state => {
                var settings = Settings();
                settings.generation = Guid.NewGuid().ToString("D");
                PolicyStore.Write("Settings", settings);
                return 0;
            });
        }

        internal static void ClearAuthorization(bool removePairing) {
            Locked(state => {
                var settings = Settings();
                settings.studentSid = null;
                settings.startAppIdentity = false;
                settings.recoveryRequired = false;
                settings.generation = Guid.NewGuid().ToString("D");
                PolicyStore.Write("Settings", settings);
                RequireRestore(state);
                if (removePairing) {
                    using (var identity = Registry.LocalMachine.OpenSubKey(Station.Root + @"\Identity", true)) {
                        if (identity != null) {
                            identity.DeleteValue("Connection", false);
                            identity.DeleteValue("Pending", false);
                        }
                    }
                    PolicyStore.WriteRequest(null);
                }
                return 0;
            });
        }

        internal static int InstallerRestore() {
            try {
                if (!WindowsIdentity.GetCurrent().IsSystem) return 1;
                var deadline = DateTime.UtcNow.AddSeconds(200);
                while (true) {
                    var result = Locked(state => {
                        var settings = Settings();
                        if (!settings.recoveryRequired) {
                            settings.recoveryRequired = true;
                            PolicyStore.Write("Settings", settings);
                        }
                        var restored = RestoreOwned(state);
                        WriteReport(null, null, restored);
                        if (RecordRestoration(state, restored) == null) {
                            settings.recoveryRequired = false;
                            PolicyStore.Write("Settings", settings);
                        }
                        return restored;
                    });
                    if (Restored(result)) break;
                    if (!InstallerCanWait(result) || DateTime.UtcNow >= deadline) return 1;
                    Thread.Sleep(3000);
                }
                string directory = Path.Combine(Path.GetDirectoryName(typeof(Station).Assembly.Location), "Policy State");
                try {
                    File.Delete(Path.Combine(directory, "host.lock"));
                    File.Delete(Path.Combine(directory, "engine.lock"));
                    Directory.Delete(directory, false);
                } catch (IOException) { /* Keep any recovery information still present. */ }
                return 0;
            } catch (Exception) { return 1; }
        }

        private void Run() {
            while (!stopping) {
                try { Locked(state => { Tick(state); return 0; }); }
                catch (Exception) { /* Reattempt protected storage or engine access after a transient failure. */ }
                if (!stopping) wake.WaitOne(3000);
            }
        }

        private void Tick(string state) {
            var settings = Settings();
            var identity = Station.ReadIdentity("Connection");
            string binding = PolicyStore.Binding(identity);
            var request = PolicyStore.ReadRequest();
            bool current = request != null && binding != null && request.binding == binding;
            var desired = current && request.connection == null && PolicyValidation.ValidReply(request.desired) ? request.desired : null;
            string requestedScan = current && PolicyStore.Token(request.scan) ? request.scan : null;
            string sid = StudentAccount.IsStandard(settings.studentSid) ? settings.studentSid : null;
            bool loaded = StudentAccount.HiveLoaded(sid);
            bool newInventory = inventory == null || DateTime.UtcNow >= nextScan || generation != settings.generation ||
                observedSid != sid || observedBinding != binding || wasLoaded != loaded || (requestedScan != null && requestedScan != scan);
            if (newInventory) {
                inventory = Inventory.Scan(sid, settings.portable);
                generation = settings.generation;
                observedSid = sid;
                observedBinding = binding;
                wasLoaded = loaded;
                scan = requestedScan;
                nextScan = DateTime.UtcNow.AddMinutes(5);
                PolicyStore.Write("Inventory", new HostInventory {binding=binding,scan=scan,force=generation,items=inventory.Items});
            }

            string stamp = (current ? request.connection + Station.Json(request.desired) : binding) + "|" + settings.generation + "|" + loaded + "|" + settings.recoveryRequired;
            if (stamp == observedRequest && !newInventory && DateTime.UtcNow < nextApply) return;
            var owned = PolicyStore.Read<AppliedPolicy>("Applied");
            PolicyResult result;
            if (owned != null && (owned.sid != sid || owned.binding != binding || settings.recoveryRequired || (current && request.connection != null))) {
                result = RestoreOwned(state);
                RecordRestoration(state, result);
                if (!Restored(result)) {
                    WriteReport(binding, desired == null ? null : desired.revision, result);
                    nextApply = DateTime.UtcNow.AddSeconds(30);
                    observedRequest = stamp;
                    return;
                }
            }
            if (sid != null && !settings.recoveryRequired && settings.startAppIdentity && desired != null && desired.policy.apps.mode != "OFF")
                StartAppIdentity();
            if (desired != null && desired.policy.apps.mode == "OFF" && desired.policy.web.mode == "OFF") {
                result = RestoreOwned(state);
                if (owned != null) RecordRestoration(state, result);
            } else if (sid == null || binding == null || settings.recoveryRequired || (current && request.connection != null)) {
                string status = current && request.connection == "UNSUPPORTED" ? "UNSUPPORTED" : "UNMANAGED";
                result = new PolicyResult {AppsStatus=status,WebStatus=status,
                    Detail=settings.recoveryRequired ? "安装或卸载中断，已暂停本机策略，请检查恢复状态后重新保存授权。" : null};
            } else if (!loaded) {
                result = new PolicyResult {
                    AppsStatus=owned == null && desired != null && desired.policy.apps.mode == "OFF" ? "UNMANAGED" : "PENDING",
                    WebStatus=owned == null && desired != null && desired.policy.web.mode == "OFF" ? "UNMANAGED" : "PENDING",
                    Detail="等待选定的学生账户登录。"
                };
            } else if (desired == null) {
                result = new PolicyResult {AppsStatus="PENDING",WebStatus="PENDING",Detail="等待网站下发策略。"};
            } else {
                if (owned == null || owned.sid != sid || owned.binding != binding)
                    PolicyStore.Write("Applied", new AppliedPolicy {sid=sid,binding=binding});
                var programs = new Dictionary<string,string>(StringComparer.Ordinal);
                foreach (string id in desired.policy.apps.entries) {
                    string path;
                    if (inventory.Programs.TryGetValue(id, out path) && Inventory.ProtectedExecutable(path) != null)
                        programs.Add(id, path);
                }
                result = PolicyEngine.Apply(sid, identity.site, new ClassroomPolicy {
                    AppsMode=desired.policy.apps.mode, AppIds=desired.policy.apps.entries,
                    WebMode=desired.policy.web.mode, Domains=desired.policy.web.entries
                }, programs, state, new HashSet<string>(inventory.Items.Select(app => app.id), StringComparer.Ordinal));
            }
            WriteReport(binding, desired == null ? null : desired.revision, result);
            observedRequest = stamp;
            bool retry = new[] {result.AppsStatus,result.WebStatus}.Any(status => status == "PENDING" || status == "FAILED" || status == "PARTIAL");
            bool waitForSoftware = desired != null && desired.policy.apps.mode != "OFF" &&
                (result.AppsStatus == "CONFIGURED" || result.AppsStatus == "PENDING");
            nextApply = DateTime.UtcNow.AddSeconds(waitForSoftware ? 10 : retry ? 30 : 300);
        }

        private static void StartAppIdentity() {
            try {
                using (var service = new ServiceController("AppIDSvc")) {
                    if (service.Status == ServiceControllerStatus.Stopped) service.Start();
                    if (service.Status != ServiceControllerStatus.Running)
                        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(4));
                }
            } catch (Exception) { /* The engine reports an unavailable AppLocker capability. */ }
        }

        private static string Status(string value) {
            switch (value) {
                case "APPLIED": case "CONFIGURED": case "PENDING": case "UNMANAGED": case "UNSUPPORTED":
                case "CONFLICT": case "FAILED": case "PARTIAL": return value;
                default: return "FAILED";
            }
        }

        private static string StatusText(string value) {
            switch (Status(value)) {
                case "APPLIED": return "已生效或已恢复";
                case "CONFIGURED": return "已写入，等待客户端刷新";
                case "PENDING": return "等待选定学生账户登录或策略同步";
                case "UNMANAGED": return "未启用或未获本机授权";
                case "UNSUPPORTED": return "客户端或系统能力不可用";
                case "CONFLICT": return "存在其他本机或组织策略";
                case "PARTIAL": return "部分设置无法处理";
                default: return "执行或恢复失败，请检查本机管理界面";
            }
        }

        private static string SafeDetail(PolicyResult result) {
            return "软件：" + StatusText(result.AppsStatus) + "。浏览器：" + StatusText(result.WebStatus) + "。";
        }

        private static void WriteReport(string binding, string revision, PolicyResult result) {
            string safe = SafeDetail(result);
            // Engine details use fixed messages and summary counts, without local paths or account information.
            string detail = String.IsNullOrEmpty(result.Detail) ? safe : result.Detail;
            PolicyStore.Write("LocalStatus", new LocalPolicyStatus {
                apps=Status(result.AppsStatus), web=Status(result.WebStatus), detail=detail});
            if (binding != null && revision != null) {
                PolicyStore.Write("Report", new HostReport { binding=binding,report=new DeviceReport {
                    revision=revision,appsStatus=Status(result.AppsStatus),webStatus=Status(result.WebStatus),
                    detail=detail.Length <= 1000 ? detail : safe
                }});
            } else PolicyStore.Write("Report", null);
        }
    }
}
