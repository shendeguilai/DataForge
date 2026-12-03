using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace DataForge.Classroom {
    internal enum AppLockerRuntime { Waiting, Loaded, Rejected }

    internal sealed class AppLockerSnapshot {
        internal XElement Local;
        internal XElement Effective;
        internal bool Supported;
        internal bool IdentityRunning;
        internal bool ExternalManagement;
        internal string UnavailableDetail;
    }

    internal interface IAppLockerPolicy {
        AppLockerSnapshot Read();
        XElement[] Hashes(string[] paths);
        bool Verify(XElement policy, string sid, string[] allowed, string[] denied, string maintenanceProbe);
        bool Replace(XElement expected, XElement next, bool activation);
        AppLockerRuntime Refresh(XElement expected, bool activation, DateTime since, XElement displaced);
    }

    internal interface IPolicyPrograms {
        string Resolve(string path);
        bool Protected(string path);
        string[] AllowExceptions();
        string[] Probes();
    }

    internal sealed class AppLockerTrack {
        private const string StateFile = "app-locker.xml";
        private const string Everyone = "S-1-1-0";
        private readonly IAppLockerPolicy store;
        private readonly IPolicyPrograms programs;
        private readonly PolicyFiles state;

        internal AppLockerTrack(IAppLockerPolicy store, IPolicyPrograms programs, PolicyFiles state) {
            this.store = store; this.programs = programs; this.state = state;
        }

        internal TrackResult Apply(string sid, string mode, string[] ids, IDictionary<string, string> inventory,
                                  ISet<string> detectedAppIds = null) {
            PolicyEngine.ValidateMode(mode);
            bool active = mode == "ALLOW" || (mode == "BLOCK" && ids.Length > 0);
            XElement saved = state.Read(StateFile);
            if (saved == null && !active) return Result("UNMANAGED", "没有需要恢复的 AppLocker 规则。");
            if (saved != null && (saved.Name != "AppLockerOwnership" || (string)saved.Attribute("version") != "1" ||
                                  (string)saved.Attribute("sid") != sid))
                return Result("CONFLICT", "本机策略状态属于另一账户或无法识别，需要本机管理员检查。");

            XElement old = SavedPolicy(saved, "Current");
            XElement pending = SavedPolicy(saved, "Next");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int absent = 0;
            int unconfirmed = 0;
            int protectedCount = 0;
            if (active) {
                foreach (string id in ids) {
                    string path;
                    if (inventory == null || !inventory.TryGetValue(id, out path)) {
                        if (detectedAppIds != null && !detectedAppIds.Contains(id)) absent++;
                        else unconfirmed++;
                        continue;
                    }
                    path = programs.Resolve(path);
                    if (path == null) unconfirmed++;
                    else if (programs.Protected(path)) protectedCount++;
                    else paths.Add(path);
                }
                if (paths.Count == 0 && unconfirmed > 0)
                    return Result("PENDING", "本机清单中的软件仍待管理员确认，已保留此前规则。");
                if (paths.Count == 0 && protectedCount > 0)
                    return Result("CONFLICT", "清单仅命中系统、安全、浏览器或维护组件，已保留此前规则。");
                if (mode == "BLOCK" && paths.Count == 0 && saved == null)
                    return Result("UNMANAGED", "本机盘点没有发现清单中的软件，无需添加禁用规则。");
            }
            AppLockerSnapshot live = store.Read();
            if (!live.Supported || live.Local == null || live.Effective == null)
                return Result("UNSUPPORTED", live.UnavailableDetail ?? "当前 Windows 不提供可用的 AppLocker 本地策略接口。");
            XElement localOwned = Slice(live.Local, true);
            bool resuming = pending != null && PolicyEqual(localOwned, pending);
            XElement previous = old;
            DateTime since = resuming ? RuntimeStart(saved) : DateTime.UtcNow;
            if (resuming) old = pending;
            if (!PolicyEqual(localOwned, old))
                return Result("CONFLICT", "本地 EXE 或打包应用规则已被外部更改，已保留现有规则。");

            if (!active || (mode == "BLOCK" && paths.Count == 0))
                return Restore(sid, live, old, resuming, since, previous);
            if (IsNeutral(old) || (resuming && PolicyEqual(old, Empty()))) {
                TrackResult restored = Restore(sid, live, old, resuming, since, previous);
                return restored.Status == "APPLIED" ? Result("PENDING", "旧规则已撤回，等待应用更新的软件规则。") : restored;
            }
            bool effectivePending = resuming && PolicyEqual(live.Effective, previous);
            if (live.ExternalManagement || !PolicyEqual(Slice(live.Local, false), Empty()) ||
                (!effectivePending && !PolicyEqual(live.Effective, old))) {
                if (!PolicyEqual(old, Empty()) && (live.ExternalManagement || !PolicyEqual(Slice(live.Effective, false), Empty()) ||
                    ForeignRules(live.Effective, old))) {
                    TrackResult restore = Restore(sid, live, old, resuming, since, previous);
                    if (restore.Status != "APPLIED" && restore.Status != "UNMANAGED") return restore;
                }
                return Result("CONFLICT", "检测到组织管理或现有 AppLocker 规则，已保留组织规则。");
            }
            if (!live.IdentityRunning) return Result("UNSUPPORTED", "Application Identity 服务尚未运行，需要本机管理员启用。");

            string[] selected = paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
            XElement[] hashes = mode == "ALLOW" && selected.Length > 0 ? store.Hashes(selected) : new XElement[0];
            if (mode == "ALLOW" && selected.Length > 0 && hashes.Length == 0)
                return Result("FAILED", "无法取得已确认程序的 AppLocker 文件哈希。");
            XElement desired = Rules(sid, mode, selected, programs.AllowExceptions(), hashes);
            string[] probes = programs.Probes();
            string[] allowed = mode == "ALLOW" ? probes.Concat(selected).ToArray() : probes;
            string[] denied = mode == "BLOCK" ? selected : new string[0];
            string maintenance = selected.FirstOrDefault() ?? probes.FirstOrDefault();

            if (PolicyEqual(old, desired)) {
                if (!PolicyEqual(live.Effective, desired) && !effectivePending)
                    return Result("PENDING", "等待 Windows 发布本地软件策略。");
                if (!store.Verify(desired, sid, allowed, denied, maintenance))
                    return Result("CONFLICT", "有效软件策略未通过系统规则核验，需要本机管理员检查。");
                if (!resuming && (string)saved.Attribute("runtimeVerified") == "true") return Applied(absent, unconfirmed, protectedCount);
                AppLockerRuntime runtime = Refresh(live.Local, true, since, null);
                if (runtime == AppLockerRuntime.Waiting) return WaitingForRuntime();
                if (runtime == AppLockerRuntime.Rejected) {
                    if (resuming) return RecoverFailure(sid, previous, desired, previous, true);
                    return Result("FAILED", "Windows 拒绝加载原有软件策略，请由本机管理员恢复。");
                }
                Settle(sid, desired, true);
                return Applied(absent, unconfirmed, protectedCount);
            }
            if (effectivePending && !PolicyEqual(live.Effective, old)) {
                if (Refresh(live.Local, true, since, null) != AppLockerRuntime.Loaded) return WaitingForRuntime();
                return Result("PENDING", "Windows 已刷新此前的本地软件策略，等待应用更新后的清单。");
            }
            if (!store.Verify(desired, sid, allowed, denied, maintenance))
                return Result("FAILED", "新软件规则未通过 Windows 预检，未写入。");
            since = DateTime.UtcNow;
            Save(sid, old, desired, false, since);
            if (!TryReplace(live.Local, desired, true)) {
                return RecoverFailure(sid, old, desired, live.Local, false);
            }
            AppLockerRuntime appliedRuntime = Refresh(desired, true, since, null);
            if (appliedRuntime == AppLockerRuntime.Waiting) return WaitingForRuntime();
            try {
                AppLockerSnapshot applied = store.Read();
                if (appliedRuntime == AppLockerRuntime.Loaded && applied.IdentityRunning && !applied.ExternalManagement && PolicyEqual(applied.Local, desired) &&
                    PolicyEqual(applied.Effective, desired) && store.Verify(applied.Effective, sid, allowed, denied, maintenance)) {
                    Settle(sid, desired, true);
                    return Applied(absent, unconfirmed, protectedCount);
                }
            } catch (Exception) { }
            return RecoverFailure(sid, old, desired, live.Local, true);
        }

        private TrackResult Restore(string sid, AppLockerSnapshot live, XElement owned, bool resuming, DateTime since, XElement displaced) {
            if (PolicyEqual(owned, Empty())) {
                if (resuming) {
                    if (Refresh(live.Local, false, since, displaced) != AppLockerRuntime.Loaded)
                        return Result("PENDING", "等待 Windows 确认已撤销的软件规则。");
                    live = store.Read();
                }
                if (HasOwnedRule(live.Effective)) return Result("PENDING", "等待 Windows 刷新已撤销的本地软件规则。");
                state.Remove(StateFile);
                return Result("APPLIED", "已核实本产品的软件规则已清除。");
            }

            // Apply a uniquely identifiable, unrestricted baseline before clearing this otherwise empty GPO.
            // Windows can keep enforcing an old cached EXE policy after the local XML first becomes empty.
            if (!IsNeutral(owned) && !live.ExternalManagement && PolicyEqual(live.Local, owned) && PolicyEqual(live.Effective, owned)) {
                XElement neutral = Neutral();
                since = DateTime.UtcNow;
                Save(sid, owned, neutral, false, since);
                if (!TryReplace(live.Local, neutral, true)) return RecoverFailure(sid, owned, neutral, live.Local, false);
                since = DateTime.UtcNow;
                Save(sid, owned, neutral, false, since);
                return Restore(sid, store.Read(), neutral, true, since, owned);
            }
            if (IsNeutral(owned) && !live.ExternalManagement && PolicyEqual(live.Local, owned) &&
                Refresh(owned, true, since, displaced) != AppLockerRuntime.Loaded)
                return Result("PENDING", "等待 Windows 确认已撤回学生软件限制。");

            live = store.Read();
            if (!PolicyEqual(Slice(live.Local, true), owned))
                return Result("CONFLICT", "清理前检测到外部软件规则变更，已保留现有规则。");
            XElement preserved = RemoveOwnedCollections(live.Local);
            since = DateTime.UtcNow;
            Save(sid, owned, Empty(), false, since);
            if (!TryReplace(live.Local, preserved, false)) return RecoverFailure(sid, owned, Empty(), live.Local, false);
            since = DateTime.UtcNow;
            Save(sid, owned, Empty(), false, since);
            if (Refresh(preserved, false, since, owned) != AppLockerRuntime.Loaded)
                return Result("PENDING", "本地软件规则已移除，等待 Windows 确认撤销结果。");
            try {
                var after = store.Read();
                if (!PolicyEqual(after.Local, preserved)) return Result("PARTIAL", "移除后本地策略发生变化，保留恢复记录。");
                if (HasOwnedRule(after.Effective)) return Result("PENDING", "本地规则已清除，等待 Windows 刷新有效策略。");
                state.Remove(StateFile);
                return Result("APPLIED", "已核实本产品的软件规则已清除。");
            } catch (Exception) { return Result("PARTIAL", "移除后无法读取有效策略，保留恢复记录。"); }
        }

        private TrackResult RecoverFailure(string sid, XElement previous, XElement desired, XElement previousLocal, bool wrote) {
            try {
                var current = store.Read();
                if (PolicyEqual(current.Local, previousLocal)) {
                    Settle(sid, previous, false);
                    return Result(wrote ? "FAILED" : "CONFLICT", "更新未生效，已保留原有本地策略。");
                }
                if (PolicyEqual(current.Local, desired)) {
                    DateTime since = DateTime.UtcNow;
                    Save(sid, Slice(current.Local, true), previous, false, since);
                    if (TryReplace(current.Local, previousLocal, false) && Refresh(previousLocal, false, since, Slice(current.Local, true)) == AppLockerRuntime.Loaded &&
                        PolicyEqual(store.Read().Local, previousLocal)) {
                        Settle(sid, previous, true);
                        return Result("FAILED", "更新未通过核验，已恢复此前的本地策略。");
                    }
                }
            } catch (Exception) { }
            return Result("PARTIAL", "无法确认本轮软件策略已完全恢复，保留本机恢复记录。");
        }

        private bool TryReplace(XElement previous, XElement next, bool activation) {
            try { return store.Replace(previous, next, activation); }
            catch (Exception) { return false; }
        }

        private AppLockerRuntime Refresh(XElement expected, bool activation, DateTime since, XElement displaced) {
            try { return store.Refresh(expected, activation, since, displaced); }
            catch (Exception) { return AppLockerRuntime.Waiting; }
        }

        private static TrackResult WaitingForRuntime() {
            return Result("CONFIGURED", "本地软件规则已写入，等待 Windows 确认实际加载。");
        }

        private static DateTime RuntimeStart(XElement saved) {
            long ticks;
            return Int64.TryParse((string)saved.Attribute("runtimeSince"), NumberStyles.None, CultureInfo.InvariantCulture, out ticks) &&
                ticks > 0 && ticks <= DateTime.UtcNow.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : DateTime.UtcNow;
        }

        private void Settle(string sid, XElement policy, bool verified) {
            if (PolicyEqual(policy, Empty())) state.Remove(StateFile);
            else Save(sid, policy, null, verified, DateTime.UtcNow);
        }

        private void Save(string sid, XElement current, XElement next, bool verified, DateTime since) {
            state.Write(StateFile, new XElement("AppLockerOwnership", new XAttribute("version", "1"), new XAttribute("sid", sid),
                new XAttribute("runtimeVerified", verified ? "true" : "false"), new XAttribute("runtimeSince", since.Ticks),
                new XElement("Current", current), next == null ? null : new XElement("Next", next)));
        }

        private static XElement SavedPolicy(XElement saved, string item) {
            XElement part = saved == null ? null : saved.Element(item);
            if (part == null) return item == "Current" ? Empty() : null;
            XElement policy = part.Element("AppLockerPolicy");
            if (policy == null) throw new InvalidDataException("Corrupt AppLocker ownership state.");
            return policy;
        }

        private static TrackResult Result(string status, string detail) { return new TrackResult(status, detail); }
        private static TrackResult Applied(int absent, int unconfirmed, int protectedCount) {
            bool partial = unconfirmed > 0 || protectedCount > 0;
            string detail = "Windows 已确认加载 AppLocker 策略，已核验学生和维护身份的规则匹配。";
            if (absent > 0) detail += absent.ToString(CultureInfo.InvariantCulture) + " 项软件未在本机盘点到。";
            if (unconfirmed > 0) detail += unconfirmed.ToString(CultureInfo.InvariantCulture) + " 项本机软件待管理员确认。";
            if (protectedCount > 0) detail += protectedCount.ToString(CultureInfo.InvariantCulture) + " 项系统、安全或维护组件已跳过。";
            return Result(partial ? "PARTIAL" : "APPLIED", detail);
        }

        internal static XElement Rules(string sid, string mode, string[] paths, string[] protectedPaths, XElement[] hashes) {
            // A universal baseline avoids AppLocker's implicit deny for every other account.
            var exe = Collection("Exe", PathRule("Everyone executables", Everyone, "Allow", "*", null));
            // AppLocker otherwise blocks packaged apps when EXE enforcement is enabled (event 8027).
            var appx = Collection("Appx", Rule("FilePublisherRule", "Everyone signed packaged apps", Everyone, "Allow", "appx",
                new XElement("FilePublisherCondition", new XAttribute("PublisherName", "*"), new XAttribute("ProductName", "*"),
                    new XAttribute("BinaryName", "*"), new XElement("BinaryVersionRange", new XAttribute("LowSection", "*"),
                        new XAttribute("HighSection", "*"))), null));
            if (mode == "ALLOW") {
                var exceptions = protectedPaths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .Select(PathCondition).Concat(hashes.OrderBy(hash => hash.ToString(SaveOptions.DisableFormatting), StringComparer.Ordinal));
                exe.Add(PathRule("Selected student except approved executables", sid, "Deny", "*", new XElement("Exceptions", exceptions)));
                foreach (string folder in new[] { @"%WINDIR%\Temp\*", @"%WINDIR%\Tasks\*", @"%WINDIR%\Tracing\*",
                    @"%SYSTEM32%\Tasks\*", @"%SYSTEM32%\spool\drivers\color\*", @"%SYSTEM32%\Microsoft\Crypto\RSA\MachineKeys\*" }) {
                    exe.Add(PathRule("Selected student writable Windows folder", sid, "Deny", folder, null));
                }
            } else {
                foreach (string path in paths) exe.Add(PathRule("Selected student blocked executable", sid, "Deny", path, null));
            }
            var policy = Empty();
            policy.Add(exe, appx);
            return policy;
        }

        private static XElement Neutral() {
            var policy = Rules(Everyone, "BLOCK", new string[0], new string[0], new XElement[0]);
            XElement exe = policy.Elements("RuleCollection").Single(collection => (string)collection.Attribute("Type") == "Exe");
            exe.ReplaceNodes(PathRule("Restore baseline executables", Everyone, "Allow", "*", null, "restore"));
            return policy;
        }

        private static bool IsNeutral(XElement policy) { return PolicyEqual(policy, Neutral()); }

        private static XElement Collection(string type, params XElement[] rules) {
            return new XElement("RuleCollection", new XAttribute("Type", type), new XAttribute("EnforcementMode", "Enabled"), rules);
        }

        private static XElement PathRule(string name, string sid, string action, string path, XElement exceptions, string identity = "") {
            return Rule("FilePathRule", name, sid, action, path.ToUpperInvariant() + identity, PathCondition(path), exceptions);
        }

        private static XElement PathCondition(string path) { return new XElement("FilePathCondition", new XAttribute("Path", path)); }

        private static XElement Rule(string type, string name, string sid, string action, string key, XElement condition, XElement exceptions) {
            byte[] identifier;
            using (var sha = SHA256.Create()) identifier = sha.ComputeHash(Encoding.UTF8.GetBytes("DataForge Classroom|" + sid + "|" + action + "|" + key));
            return new XElement(type, new XAttribute("Id", new Guid(identifier.Take(16).ToArray()).ToString("D", CultureInfo.InvariantCulture)),
                new XAttribute("Name", "DataForge Classroom: " + name), new XAttribute("Description", "Managed by DataForge Classroom"),
                new XAttribute("UserOrGroupSid", sid), new XAttribute("Action", action), new XElement("Conditions", condition), exceptions);
        }

        internal static XElement Empty() { return new XElement("AppLockerPolicy", new XAttribute("Version", "1")); }

        private static bool OwnCollection(XElement collection) {
            string type = (string)collection.Attribute("Type");
            return collection.Name == "RuleCollection" && (type == "Exe" || type == "Appx");
        }

        private static XElement Slice(XElement policy, bool ownedTypes) {
            var result = ownedTypes ? Empty() : new XElement(policy.Name, policy.Attributes());
            result.Add(policy.Elements().Where(collection => OwnCollection(collection) == ownedTypes));
            return result;
        }

        private static XElement RemoveOwnedCollections(XElement policy) { return Slice(policy, false); }

        private static bool HasOwnedRule(XElement policy) {
            return policy != null && policy.Elements().Where(OwnCollection).SelectMany(collection => collection.Elements()).Any(rule =>
                (string)rule.Attribute("Description") == "Managed by DataForge Classroom" &&
                ((string)rule.Attribute("Name") ?? "").StartsWith("DataForge Classroom: ", StringComparison.Ordinal));
        }

        private static bool ForeignRules(XElement current, XElement previous) {
            return current.Elements().Where(OwnCollection).SelectMany(collection => collection.Elements()).Any(rule =>
                !previous.Elements().SelectMany(collection => collection.Elements()).Any(old => XElement.DeepEquals(Normalize(old), Normalize(rule))));
        }

        internal static bool PolicyEqual(XElement left, XElement right) {
            if (left == null || right == null) return left == right;
            return XElement.DeepEquals(Normalize(left), Normalize(right));
        }

        private static XElement Normalize(XElement element) {
            var attributes = element.Attributes().OrderBy(attribute => attribute.Name.ToString(), StringComparer.Ordinal);
            var children = element.Elements().Where(child => child.Name != "RuleCollection" || child.HasElements ||
                ((string)child.Attribute("EnforcementMode") != "NotConfigured" && child.Attribute("EnforcementMode") != null) ||
                child.Attributes().Any(attribute => attribute.Name != "Type" && attribute.Name != "EnforcementMode"));
            return new XElement(element.Name, attributes, children.Select(Normalize).OrderBy(child => child.ToString(SaveOptions.DisableFormatting), StringComparer.Ordinal),
                element.HasElements ? null : element.Value);
        }
    }
}
