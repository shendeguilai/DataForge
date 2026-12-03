using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace DataForge.Classroom {
    public sealed class PolicyAxis {
        public string mode { get; set; }
        public string[] entries { get; set; }
    }

    public sealed class DevicePolicy {
        public PolicyAxis apps { get; set; }
        public PolicyAxis web { get; set; }
    }

    public sealed class PolicyReply {
        public string revision { get; set; }
        public DevicePolicy policy { get; set; }
        public bool scanRequested { get; set; }
    }

    public sealed class HostRequest {
        public string binding { get; set; }
        public string scan { get; set; }
        public string connection { get; set; }
        public PolicyReply desired { get; set; }
    }

    public sealed class HostInventory {
        public string binding { get; set; }
        public string scan { get; set; }
        public string force { get; set; }
        public InstalledApp[] items { get; set; }
    }

    public sealed class DeviceReport {
        public string revision { get; set; }
        public string appsStatus { get; set; }
        public string webStatus { get; set; }
        public string detail { get; set; }
    }

    public sealed class HostReport {
        public string binding { get; set; }
        public DeviceReport report { get; set; }
    }

    internal static class PolicyStore {
        private const string Root = Station.Root + @"\Policy";
        private const string StateKey = Root + @"\State";
        private const string StatusKey = Root + @"\Status";
        private const string RequestKey = Root + @"\Request";
        private static bool initialized;

        private static RegistrySecurity Security(RegistryRights deviceRights) {
            var security = new RegistrySecurity();
            security.SetAccessRuleProtection(true, false);
            foreach (var type in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                security.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(type, null), RegistryRights.FullControl, AccessControlType.Allow));
            if (deviceRights != 0) security.AddAccessRule(new RegistryAccessRule(Station.DeviceServiceSid(), deviceRights, AccessControlType.Allow));
            return security;
        }

        private static void InitializeKey(string keyPath, RegistryRights deviceRights) {
            using (Registry.LocalMachine.CreateSubKey(keyPath, RegistryKeyPermissionCheck.ReadWriteSubTree, Security(deviceRights))) {}
            using (var key = Registry.LocalMachine.OpenSubKey(keyPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ChangePermissions))
                key.SetAccessControl(Security(deviceRights));
        }

        internal static void Initialize() {
            if (initialized) return;
            InitializeKey(Root, 0);
            InitializeKey(StateKey, 0);
            InitializeKey(StatusKey, RegistryRights.ReadKey);
            InitializeKey(RequestKey, RegistryRights.ReadKey | RegistryRights.SetValue);
            initialized = true;
        }

        private static string KeyFor(string name) {
            return name == "Inventory" || name == "Report" ? StatusKey : StateKey;
        }

        private static T ReadValue<T>(string path, string name, int limit) where T : class {
            using (var key = Registry.LocalMachine.OpenSubKey(path)) {
                string json = key == null ? null : key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                if (String.IsNullOrEmpty(json) || json.Length > limit) return null;
                try { return Station.Decode<T>(json); }
                catch (Exception) { return null; }
            }
        }

        internal static T Read<T>(string name) where T : class {
            return ReadValue<T>(KeyFor(name), name, 950000);
        }

        internal static void Write(string name, object value) {
            using (var key = Registry.LocalMachine.OpenSubKey(KeyFor(name), true)) {
                if (value == null) key.DeleteValue(name, false);
                else key.SetValue(name, Station.Json(value), RegistryValueKind.String);
                if (name == "Applied" || name == "Settings") key.Flush();
            }
        }

        internal static HostRequest ReadRequest() { return ReadValue<HostRequest>(RequestKey, "Desired", 100000); }

        internal static void WriteRequest(HostRequest value) {
            using (var key = Registry.LocalMachine.OpenSubKey(RequestKey, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.SetValue)) {
                if (key == null) return;
                if (value == null) key.DeleteValue("Desired", false);
                else key.SetValue("Desired", Station.Json(value), RegistryValueKind.String);
            }
        }

        internal static string Binding(Identity identity) {
            return identity == null ? null : Inventory.Hash(identity.site + "\0" + identity.key);
        }

        internal static bool Token(string input) {
            Guid value;
            return input != null && input.Length == 36 && Guid.TryParseExact(input, "D", out value) && value.ToString("D") == input;
        }
    }

    internal static class PolicyValidation {
        private static readonly Regex AppId = new Regex(@"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant);
        private static readonly Regex Label = new Regex(@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant);

        private static bool Domain(string name) {
            if (name == null || name.Length < 3 || name.Length > 253) return false;
            string[] labels = name.Split('.');
            return labels.Length >= 2 && labels.All(label => Label.IsMatch(label)) && labels.Last().Any(c => c >= 'a' && c <= 'z');
        }

        private static bool ValidAxis(PolicyAxis axis, Func<string,bool> valid) {
            return axis != null && (axis.mode == "OFF" || axis.mode == "ALLOW" || axis.mode == "BLOCK") &&
                axis.entries != null && axis.entries.Length <= 256 && axis.entries.All(valid) &&
                axis.entries.Distinct(StringComparer.Ordinal).Count() == axis.entries.Length;
        }

        internal static bool ValidReply(PolicyReply reply) {
            return reply != null && PolicyStore.Token(reply.revision) && reply.policy != null &&
                ValidAxis(reply.policy.apps, id => id != null && AppId.IsMatch(id)) && ValidAxis(reply.policy.web, Domain);
        }
    }

    internal sealed class PolicySync {
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private volatile bool stopping;
        private volatile string heartbeatRevoked;
        private string binding, inventoryHash, reportHash, scan, force;
        private DateTime lastInventory, nextPoll;
        private Thread worker;

        internal void Start() {
            stopping = false;
            worker = new Thread(Run) { IsBackground=true };
            worker.Start();
        }

        internal void Stop() {
            stopping = true;
            wake.Set();
            if (worker != null) worker.Join(5500);
        }

        internal void HeartbeatRevoked(Identity identity) {
            heartbeatRevoked = PolicyStore.Binding(identity);
            wake.Set();
        }

        private void Run() {
            while (!stopping) {
                try { Tick(); }
                catch (Exception) { nextPoll = DateTime.UtcNow.AddSeconds(15); }
                if (!stopping) wake.WaitOne(3000);
            }
        }

        private void Tick() {
            var identity = Station.ReadIdentity("Connection");
            string current = PolicyStore.Binding(identity);
            if (current != binding) {
                binding = current;
                lastInventory = DateTime.MinValue;
                nextPoll = DateTime.MinValue;
                inventoryHash = reportHash = scan = force = null;
            }
            if (binding == null) return;
            if (heartbeatRevoked == binding) {
                SetDisconnected("REVOKED");
                nextPoll = DateTime.MinValue;
                heartbeatRevoked = null;
            }
            var hostReport = PolicyStore.Read<HostReport>("Report");
            var report = hostReport != null && hostReport.binding == binding ? hostReport.report : null;
            string change = report == null ? null : Inventory.Hash(Station.Json(report));
            if (DateTime.UtcNow < nextPoll && change == reportHash) return;
            reportHash = change;

            var snapshot = PolicyStore.Read<HostInventory>("Inventory");
            var input = new Dictionary<string,object> { { "version", Station.Version } };
            string hash = null;
            if (snapshot != null && snapshot.binding == binding && snapshot.items != null) {
                hash = Inventory.Hash(Station.Json(snapshot.items));
                if (hash != inventoryHash || snapshot.force != force ||
                        DateTime.UtcNow-lastInventory >= TimeSpan.FromHours(6) || (scan != null && scan == snapshot.scan))
                    input.Add("inventory", snapshot.items);
            }
            if (report != null) input.Add("report", report);
            try {
                var reply = Station.Post<PolicyReply>(identity.site, "/api/classroom/device/policy-sync", input, identity.key);
                if (!PolicyValidation.ValidReply(reply)) {
                    nextPoll = DateTime.UtcNow.AddSeconds(30);
                    return;
                }
                if (input.ContainsKey("inventory")) {
                    lastInventory = DateTime.UtcNow;
                    inventoryHash = hash;
                    force = snapshot.force;
                    if (scan == snapshot.scan) scan = null;
                }
                if (reply.scanRequested && scan == null) scan = Guid.NewGuid().ToString("D");
                PolicyStore.WriteRequest(new HostRequest {binding=binding,scan=scan,desired=reply});
                nextPoll = DateTime.UtcNow.AddSeconds(scan == null ? 15 : 3);
            } catch (WebException exception) {
                var response = exception.Response as HttpWebResponse;
                int status = response == null ? 0 : (int)response.StatusCode;
                if (response != null) response.Dispose();
                if (status == 401 || status == 403) SetDisconnected("REVOKED");
                if (status == 404 || status == 405) SetDisconnected("UNSUPPORTED");
                nextPoll = DateTime.UtcNow.AddSeconds(status == 404 || status == 405 ? 180 : 15);
            }
        }

        private void SetDisconnected(string reason) {
            scan = null;
            inventoryHash = null;
            force = null;
            PolicyStore.WriteRequest(new HostRequest {binding=binding,connection=reason});
        }
    }
}
