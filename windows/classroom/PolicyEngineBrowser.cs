using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DataForge.Classroom {
    internal interface IBrowserPolicy {
        bool Loaded { get; }
        bool Installed(string browser);
        bool MachineConflict(string browser);
        Dictionary<string, string> Read(string browser);
        ISet<string> ExistingLists(string browser);
        bool Change(string browser, string location, string expected, string wanted);
        bool RemoveEmptyList(string browser, string list);
    }

    internal sealed class BrowserTrack {
        internal const string Allow = "URLAllowlist";
        internal const string Block = "URLBlocklist";
        internal static readonly string[] Browsers = { "Edge", "Chrome" };
        private readonly IBrowserPolicy store;
        private readonly PolicyFiles state;

        internal BrowserTrack(IBrowserPolicy store, PolicyFiles state) { this.store = store; this.state = state; }

        internal TrackResult Apply(string sid, string mode, string[] domains, string origin) {
            PolicyEngine.ValidateMode(mode);
            bool active = mode == "ALLOW" || (mode == "BLOCK" && domains.Length > 0);
            var desired = active ? Entries(mode, domains, PolicyEngine.OriginFilter(origin)) : new Dictionary<string, string>();
            var results = new List<TrackResult>();
            foreach (string browser in Browsers) {
                string name = StateName(sid, browser);
                var saved = state.Read(name);
                if (saved == null && !active) continue;
                if (saved == null && !store.Installed(browser)) continue;
                TrackResult result;
                try {
                    result = store.Loaded ? Reconcile(browser, name, saved, desired, active)
                        : new TrackResult("PENDING", "等待选定学生登录并加载用户配置。");
                } catch (Exception) {
                    result = new TrackResult("FAILED", "读取或核对用户浏览器策略失败。");
                }
                results.Add(new TrackResult(result.Status, browser + " " + result.Detail));
            }
            if (results.Count == 0) return active ? new TrackResult("UNSUPPORTED", "没有可管理的计算机级 Edge 或 Chrome 安装。")
                : new TrackResult("UNMANAGED", "没有需要恢复的浏览器规则。");
            string status = results[0].Status;
            if (results.Any(r => r.Status != status)) status = "PARTIAL";
            return new TrackResult(status, String.Join(" ", results.Select(r => r.Detail)));
        }

        internal static string StateName(string sid, string browser) { return "browser-" + sid + "-" + browser + ".xml"; }

        internal static Dictionary<string, string> Entries(string mode, string[] domains, string originFilter) {
            var desired = new Dictionary<string, string>();
            if (mode == "ALLOW") {
                Add(desired, Allow, new[] { originFilter }.Concat(domains));
                Add(desired, Block, new[] { "*" });
            } else {
                Add(desired, Allow, new[] { originFilter });
                Add(desired, Block, domains);
            }
            return desired;
        }

        private static void Add(Dictionary<string, string> entries, string list, IEnumerable<string> values) {
            int number = 1;
            foreach (string value in values) entries.Add(list + "/" + (number++).ToString(CultureInfo.InvariantCulture), value);
        }

        private TrackResult Reconcile(string browser, string name, XElement saved, Dictionary<string, string> desired, bool active) {
            if (saved != null && (saved.Name != "BrowserOwnership" || (string)saved.Attribute("version") != "1"))
                throw new InvalidOperationException("Unknown ownership record.");
            var previous = Load(saved == null ? null : saved.Element("Current"));
            var pending = Load(saved == null ? null : saved.Element("Next"));
            var ownedKeys = LoadKeys(saved);
            var existingKeys = store.ExistingLists(browser);
            var live = store.Read(browser);
            var owned = new Dictionary<string, string>();
            bool unsettled = saved != null && saved.Element("Next") != null;
            bool foreign = false;
            foreach (var entry in live) {
                if (Matches(previous, entry) || Matches(pending, entry)) owned.Add(entry.Key, entry.Value);
                else foreign = true;
            }
            if (active && (foreign || existingKeys.Except(ownedKeys).Any() || store.MachineConflict(browser) ||
                           (!unsettled && previous.Keys.Except(owned.Keys).Any())))
                return new TrackResult("CONFLICT", "现有浏览器规则或本机策略优先，已保留现有值。");

            if (active && Equal(owned, desired)) {
                if (unsettled) Settle(browser, name, desired, ownedKeys);
                return new TrackResult("CONFIGURED", "已读回该学生的强制策略，等待浏览器核实有效策略。");
            }
            if (!active && owned.Count == 0) {
                if (!Settle(browser, name, owned, ownedKeys)) return Partial();
                return foreign ? new TrackResult("CONFLICT", "已保留外部修改的浏览器值。")
                    : new TrackResult("APPLIED", "已核实本产品的浏览器规则已清除。");
            }

            string[] locations = owned.Keys.Union(desired.Keys).Where(key => Value(owned, key) != Value(desired, key))
                .OrderBy(key => ChangeOrder(key, desired.ContainsKey(key))).ThenBy(key => key, StringComparer.Ordinal).ToArray();
            if (active) ownedKeys.UnionWith(new[] { Allow, Block }.Except(existingKeys));
            Save(name, owned, desired, ownedKeys);
            var updated = new List<string>();
            try {
                foreach (string key in locations) {
                    if (!store.Change(browser, key, Value(owned, key), Value(desired, key))) throw new InvalidOperationException("Policy changed during write.");
                    updated.Add(key);
                }
                var verified = store.Read(browser);
                if (active && (!Equal(verified, desired) || store.MachineConflict(browser)))
                    throw new InvalidOperationException("Read-back found an external browser policy.");
                if (!active && locations.Any(verified.ContainsKey)) throw new InvalidOperationException("Read-back found a changed value.");
                if (!Settle(browser, name, desired, ownedKeys)) return Partial();
            } catch (Exception) {
                bool rolledBack = true;
                foreach (string key in Enumerable.Reverse(updated)) {
                    try { rolledBack &= store.Change(browser, key, Value(desired, key), Value(owned, key)); }
                    catch (Exception) { rolledBack = false; }
                }
                if (rolledBack) {
                    try {
                        var after = store.Read(browser);
                        rolledBack = locations.All(key => owned.ContainsKey(key) ? Value(after, key) == owned[key] : !after.ContainsKey(key));
                    } catch (Exception) { rolledBack = false; }
                }
                if (rolledBack) rolledBack = Settle(browser, name, owned, ownedKeys);
                return rolledBack ? new TrackResult("FAILED", "更新失败，已恢复本轮变更。")
                    : Partial();
            }
            if (active) return new TrackResult("CONFIGURED", "已读回该学生的强制策略，等待浏览器核实有效策略。");
            return foreign ? new TrackResult("CONFLICT", "已清除仍匹配的本产品值，并保留外部浏览器值。")
                : new TrackResult("APPLIED", "已核实本产品的浏览器规则已清除。");
        }

        private static TrackResult Partial() {
            return new TrackResult("PARTIAL", "更新未完成且有策略状态无法恢复，保留本机恢复记录。");
        }

        private static int ChangeOrder(string key, bool putting) {
            if (key.StartsWith(Allow + "/", StringComparison.Ordinal)) return putting ? 0 : 3;
            return putting ? 2 : 1;
        }

        private static bool Matches(Dictionary<string, string> entries, KeyValuePair<string, string> entry) {
            return entry.Value != null && Value(entries, entry.Key) == entry.Value;
        }

        private static bool Equal(Dictionary<string, string> first, Dictionary<string, string> second) {
            return first.Count == second.Count && first.All(entry => Matches(second, entry));
        }

        private static string Value(Dictionary<string, string> entries, string key) {
            string value;
            return entries.TryGetValue(key, out value) ? value : null;
        }

        private static Dictionary<string, string> Load(XElement items) {
            var result = new Dictionary<string, string>();
            if (items == null) return result;
            foreach (XElement entry in items.Elements("Value")) {
                string location = (string)entry.Attribute("location");
                if (!IsLocation(location)) throw new InvalidOperationException("Unexpected policy registry location.");
                result.Add(location, entry.Value);
            }
            return result;
        }

        internal static bool IsLocation(string location) {
            if (location == null) return false;
            string[] parts = location.Split('/');
            int index;
            return parts.Length == 2 && (parts[0] == Allow || parts[0] == Block) &&
                Int32.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out index) && index >= 1 && index <= 1000 &&
                parts[1] == index.ToString(CultureInfo.InvariantCulture);
        }

        private static HashSet<string> LoadKeys(XElement saved) {
            var names = new HashSet<string>();
            if (saved == null) return names;
            foreach (var key in saved.Elements("OwnedKey")) {
                if (key.Value != Allow && key.Value != Block) throw new InvalidOperationException("Unexpected policy registry key.");
                names.Add(key.Value);
            }
            return names;
        }

        private bool Settle(string browser, string name, Dictionary<string, string> entries, HashSet<string> ownedKeys) {
            if (entries.Count == 0) {
                foreach (string list in ownedKeys) {
                    try { if (!store.RemoveEmptyList(browser, list)) return false; }
                    catch (Exception) { return false; }
                }
                state.Remove(name);
            } else Save(name, entries, null, ownedKeys);
            return true;
        }

        private void Save(string name, Dictionary<string, string> current, Dictionary<string, string> next, HashSet<string> ownedKeys) {
            state.Write(name, new XElement("BrowserOwnership", new XAttribute("version", "1"),
                ownedKeys.OrderBy(key => key, StringComparer.Ordinal).Select(key => new XElement("OwnedKey", key)), SaveEntries("Current", current),
                next == null ? null : SaveEntries("Next", next)));
        }

        private static XElement SaveEntries(string name, Dictionary<string, string> entries) {
            return new XElement(name, entries.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => new XElement("Value", new XAttribute("location", entry.Key), entry.Value)));
        }
    }

    internal sealed class WindowsBrowserPolicy : IBrowserPolicy {
        private static readonly string[] Lists = { BrowserTrack.Allow, BrowserTrack.Block, "URLWhitelist", "URLBlacklist" };
        private readonly string sid;
        private readonly WindowsPolicyPrograms programs;

        [DllImport("ntdll.dll")]
        private static extern int NtQueryKey(SafeRegistryHandle key, int informationClass, IntPtr information,
                                             int informationLength, out int resultLength);

        [DllImport("KtmW32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateTransaction(IntPtr attributes, IntPtr uow, int options,
            int isolationLevel, int isolationFlags, int timeout, string description);

        [DllImport("KtmW32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CommitTransaction(SafeFileHandle transaction);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegOpenKeyTransacted(SafeRegistryHandle key, string subkey, int options, int access,
            out SafeRegistryHandle opened, SafeFileHandle transaction, IntPtr extended);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegDeleteKeyTransacted(SafeRegistryHandle key, string subkey, int access, int reserved,
            SafeFileHandle transaction, IntPtr extended);

        internal WindowsBrowserPolicy(string sid, WindowsPolicyPrograms programs) { this.sid = sid; this.programs = programs; }

        public bool Loaded {
            get {
                using (var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64))
                using (var profile = users.OpenSubKey(sid)) return profile != null;
            }
        }

        public bool Installed(string browser) { return programs.Browser(browser) != null; }

        public bool MachineConflict(string browser) {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 }) {
                using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                using (var root = machine.OpenSubKey(BrowserPath(browser))) {
                    if (root == null) continue;
                    if (KnownLists(root).Count > 0 || root.GetSubKeyNames().Intersect(Lists, StringComparer.OrdinalIgnoreCase).Any()) return true;
                }
            }
            return false;
        }

        public Dictionary<string, string> Read(string browser) {
            using (var root = OpenUserPolicyKey(BrowserPath(browser), false, false)) {
                return KnownLists(root, @"\REGISTRY\USER\" + sid + "\\" + BrowserPath(browser));
            }
        }

        public ISet<string> ExistingLists(string browser) {
            using (var root = OpenUserPolicyKey(BrowserPath(browser), false, false)) {
                return new HashSet<string>(root == null ? new string[0] : Lists.Intersect(root.GetSubKeyNames(), StringComparer.OrdinalIgnoreCase));
            }
        }

        public bool RemoveEmptyList(string browser, string list) {
            if (list != BrowserTrack.Allow && list != BrowserTrack.Block) throw new ArgumentException("Unexpected policy registry key.");
            // An empty list key is itself a browser policy. Check and delete in one registry transaction.
            const int keyRead = 0x20019;
            const int view64 = 0x0100;
            using (var root = OpenUserPolicyKey(BrowserPath(browser), true, false)) {
                if (root == null) return true;
                using (var transaction = CreateTransaction(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 3000, "DataForge empty browser policy list")) {
                    if (transaction.IsInvalid) return false;
                    SafeRegistryHandle opened;
                    int error = RegOpenKeyTransacted(root.Handle, list, 0, keyRead | view64, out opened, transaction, IntPtr.Zero);
                    if (error == 2) return true;
                    if (error != 0) return false;
                    using (opened)
                    using (var key = RegistryKey.FromHandle(opened, RegistryView.Registry64)) {
                        CheckActualKey(key, @"\REGISTRY\USER\" + sid + "\\" + BrowserPath(browser) + "\\" + list);
                        if (key.ValueCount != 0 || key.SubKeyCount != 0) return true;
                        return RegDeleteKeyTransacted(root.Handle, list, view64, 0, transaction, IntPtr.Zero) == 0 && CommitTransaction(transaction);
                    }
                }
            }
        }

        private static Dictionary<string, string> KnownLists(RegistryKey root, string expectedPath = null) {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root == null) return result;
            foreach (string list in Lists) {
                if (root.GetValueNames().Contains(list, StringComparer.OrdinalIgnoreCase)) result.Add(list, null);
                using (var policy = root.OpenSubKey(list)) {
                    if (policy == null) continue;
                    if (expectedPath != null) CheckActualKey(policy, expectedPath + "\\" + list);
                    foreach (string key in policy.GetValueNames()) result.Add(list + "/" + key,
                        policy.GetValueKind(key) == RegistryValueKind.String ? policy.GetValue(key) as string : null);
                    foreach (string key in policy.GetSubKeyNames()) result.Add(list + "//" + key, null);
                }
            }
            return result;
        }

        public bool Change(string browser, string location, string expected, string wanted) {
            if (!BrowserTrack.IsLocation(location)) throw new ArgumentException("Unexpected policy registry location.");
            string[] parts = location.Split('/');
            string path = BrowserPath(browser) + "\\" + parts[0];
            using (var key = OpenUserPolicyKey(path, true, wanted != null && expected == null)) {
                return key == null ? wanted == null && expected == null : ChangeValue(key, parts[1], expected, wanted);
            }
        }

        private RegistryKey OpenUserPolicyKey(string relative, bool writable, bool create) {
            RegistryKey parent;
            using (var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64))
                parent = users.OpenSubKey(sid, writable);
            if (parent == null) throw new InvalidOperationException("Student hive unloaded.");
            string expected = @"\REGISTRY\USER\" + sid;
            try {
                CheckActualKey(parent, expected);
                foreach (string segment in relative.Split('\\')) {
                    RegistryKey child = parent.OpenSubKey(segment, writable);
                    if (child == null && create) child = parent.CreateSubKey(segment);
                    if (child == null) return null;
                    parent.Dispose();
                    parent = child;
                    expected += "\\" + segment;
                    CheckActualKey(parent, expected);
                }
                RegistryKey result = parent;
                parent = null;
                return result;
            } finally { if (parent != null) parent.Dispose(); }
        }

        private static void CheckActualKey(RegistryKey key, string expected) {
            // Verify the kernel key object before traversing a user-owned branch or writing to it.
            const int keyNameInformation = 3;
            int size;
            NtQueryKey(key.Handle, keyNameInformation, IntPtr.Zero, 0, out size);
            if (size <= 4 || size > 32768) throw new InvalidOperationException("Cannot verify selected user's registry path.");
            IntPtr data = Marshal.AllocHGlobal(size);
            try {
                int actualSize;
                if (NtQueryKey(key.Handle, keyNameInformation, data, size, out actualSize) != 0 || actualSize > size)
                    throw new InvalidOperationException("Cannot verify selected user's registry path.");
                int nameBytes = Marshal.ReadInt32(data);
                if (nameBytes < 2 || nameBytes % 2 != 0 || nameBytes > actualSize - 4 ||
                    !String.Equals(Marshal.PtrToStringUni(IntPtr.Add(data, 4), nameBytes / 2), expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unexpected registry link in selected user's browser policy.");
            } finally { Marshal.FreeHGlobal(data); }
        }

        private static bool ChangeValue(RegistryKey key, string name, string expected, string wanted) {
            bool present = key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase);
            if (present && (key.GetValueKind(name) != RegistryValueKind.String || !(key.GetValue(name) is string))) return false;
            if ((present ? (string)key.GetValue(name) : null) != expected) return false;
            if (wanted != null) key.SetValue(name, wanted, RegistryValueKind.String);
            else if (present) key.DeleteValue(name, false);
            return true;
        }

        private static string BrowserPath(string browser) {
            if (browser == "Edge") return @"SOFTWARE\Policies\Microsoft\Edge";
            if (browser == "Chrome") return @"SOFTWARE\Policies\Google\Chrome";
            throw new ArgumentException("Unknown browser.");
        }
    }
}
