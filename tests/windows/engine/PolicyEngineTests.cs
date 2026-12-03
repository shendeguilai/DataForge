using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using DataForge.Classroom;

internal static class PolicyEngineTests {
    private const string Student = "S-1-5-21-123-456-789-1002";
    private const string Other = "S-1-5-21-123-456-789-1003";
    private const string Origin = "https://8.148.185.99";
    private static readonly string Present = new string('a', 64);
    private static readonly string Absent = new string('b', 64);
    private static readonly string Unconfirmed = new string('c', 64);
    private const string InstalledExe = @"C:\Program Files\School\lesson.exe";
    private const string ProtectedExe = @"C:\Windows\explorer.exe";
    private const string Block1 = BrowserTrack.Block + "/1";
    private const string Allow1 = BrowserTrack.Allow + "/1";

    private static int Main() {
        var cases = new Action[] { Inputs, BrowserModesAndRecovery, BrowserConflict, BrowserRollback, BrowserUncertainWrite,
            AppLockerScope, AppLockerMixedInventory, AppLockerOrganization, AppLockerRollback, AppLockerRecovery,
            AppLockerWaitsForRuntime, AppLockerRuntimeRejects, AppLockerRestoreWaitsBeforeNewRules, AppLockerRestorePreservesCompetingPolicy };
        foreach (Action test in cases) {
            test();
            Console.WriteLine("PASS " + test.Method.Name);
        }
        return 0;
    }

    private static void Inputs() {
        Equal("https://8.148.185.99:443", PolicyEngine.OriginFilter(Origin));
        Equal("https://.school.example:8443", PolicyEngine.OriginFilter("https://School.Example:8443"));
        foreach (string invalid in new[] { "https://0x080094ba", "https://8.148.185.99/?injected", "https://user@school.example",
            "http://school.example", "https://school.example/a/..", "https://127.1", "https://010.0.0.1" }) Reject(() => PolicyEngine.OriginFilter(invalid));
        foreach (string invalid in new[] { "example.com/one", "www.example.com:443", "*.example.com", "https://example.com", "8.148.185.99",
            "example.com\n", "foo..com", "localhost", "foo.@query" }) Check(!PolicyEngine.IsDomain(invalid));
        Check(PolicyEngine.IsDomain("xn--ls8h.example"));
        Reject(() => PolicyEngine.ValidateList(new[] { "C:\\Windows\\explorer.exe" }, PolicyEngine.IsId));
        Reject(() => PolicyEngine.ValidateMode("RUN"));
    }

    private static void BrowserModesAndRecovery() {
        InState(state => {
            var store = new MemoryBrowser();
            var engine = new BrowserTrack(store, state);
            store.IsLoaded = false;
            Equal("PENDING", engine.Apply(Student, "ALLOW", new string[0], Origin).Status);
            Check(store.Values.Count == 0);
            store.IsLoaded = true;
            Equal("CONFIGURED", engine.Apply(Student, "ALLOW", new[] { "lesson.example" }, Origin).Status);
            Equal("*", store.Values[Block1]);
            Equal("https://8.148.185.99:443", store.Values[Allow1]);
            Equal("lesson.example", store.Values[BrowserTrack.Allow + "/2"]);
            Equal("CONFIGURED", engine.Apply(Student, "BLOCK", new[] { "game.example" }, Origin).Status);
            Equal("game.example", store.Values[Block1]);
            Check(!store.Values.ContainsKey(BrowserTrack.Allow + "/2"));
            store.IsLoaded = false;
            Equal("PENDING", engine.Apply(Student, "OFF", new string[0], null).Status);
            Equal("UNMANAGED", engine.Apply(Other, "OFF", new string[0], null).Status);
            store.IsLoaded = true;
            Equal("APPLIED", engine.Apply(Student, "BLOCK", new string[0], null).Status);
            Check(store.Values.Count == 0 && state.Read(BrowserTrack.StateName(Student, "Edge")) == null);
        });
    }

    private static void BrowserConflict() {
        InState(state => {
            var store = new MemoryBrowser();
            var engine = new BrowserTrack(store, state);
            store.Machine = true;
            Equal("CONFLICT", engine.Apply(Student, "BLOCK", new[] { "game.example" }, Origin).Status);
            Check(store.Values.Count == 0);
            store.Machine = false;
            Equal("CONFIGURED", engine.Apply(Student, "ALLOW", new string[0], Origin).Status);
            store.Values[Allow1] = "organization.example";
            store.Values[BrowserTrack.Allow + "/9"] = null;
            Equal("CONFLICT", engine.Apply(Student, "BLOCK", new[] { "game.example" }, Origin).Status);
            Equal("CONFLICT", engine.Apply(Student, "OFF", new string[0], null).Status);
            Equal("organization.example", store.Values[Allow1]);
            Check(store.Values.ContainsKey(BrowserTrack.Allow + "/9") && !store.Values.ContainsKey(Block1));
            Check(state.Read(BrowserTrack.StateName(Student, "Edge")) == null);
        });
    }

    private static void BrowserRollback() {
        InState(state => {
            var store = new MemoryBrowser { FailOn = 2 };
            var engine = new BrowserTrack(store, state);
            Equal("FAILED", engine.Apply(Student, "ALLOW", new string[0], Origin).Status);
            Check(store.Values.Count == 0 && state.Read(BrowserTrack.StateName(Student, "Edge")) == null);
            Equal("CONFIGURED", engine.Apply(Student, "ALLOW", new string[0], Origin).Status);
            Equal("APPLIED", engine.Apply(Student, "OFF", new string[0], null).Status);
        });
    }

    private static void BrowserUncertainWrite() {
        InState(state => {
            var store = new MemoryBrowser { FailOn = 2, FailureAfterWrite = true };
            var engine = new BrowserTrack(store, state);
            Equal("PARTIAL", engine.Apply(Student, "ALLOW", new string[0], Origin).Status);
            Equal("*", store.Values[Block1]);
            Check(state.Read(BrowserTrack.StateName(Student, "Edge")).Element("Next") != null);
            Equal("APPLIED", engine.Apply(Student, "OFF", new string[0], null).Status);
            Check(store.Values.Count == 0);
        });
    }

    private static void AppLockerScope() {
        InState(state => {
            var store = new MemoryApps();
            var program = new Programs();
            var engine = new AppLockerTrack(store, program, state);
            Equal("APPLIED", engine.Apply(Student, "ALLOW", new[] { Present }, Inventory()).Status);
            XElement exe = store.Local.Elements("RuleCollection").First(c => (string)c.Attribute("Type") == "Exe");
            XElement allow = exe.Elements().Single(rule => (string)rule.Attribute("Action") == "Allow");
            Equal("S-1-1-0", (string)allow.Attribute("UserOrGroupSid"));
            Equal("*", (string)allow.Element("Conditions").Element("FilePathCondition").Attribute("Path"));
            Check(exe.Elements().Where(rule => (string)rule.Attribute("Action") == "Deny")
                .All(rule => (string)rule.Attribute("UserOrGroupSid") == Student));
            Check(exe.Descendants("FileHashCondition").Any());
            Check(exe.Descendants("FilePathCondition").Any(condition => (string)condition.Attribute("Path") == @"%WINDIR%\*"));
            XElement appx = store.Local.Elements("RuleCollection").First(c => (string)c.Attribute("Type") == "Appx");
            Equal("S-1-1-0", (string)appx.Element("FilePublisherRule").Attribute("UserOrGroupSid"));
            Equal("*", (string)appx.Descendants("FilePublisherCondition").Single().Attribute("PublisherName"));
            Equal("CONFLICT", engine.Apply(Other, "OFF", new string[0], null).Status);
            Equal("APPLIED", engine.Apply(Student, "OFF", new string[0], null).Status);
            Check(AppLockerTrack.PolicyEqual(store.Local, AppLockerTrack.Empty()));
        });
    }

    private static void AppLockerMixedInventory() {
        InState(state => {
            var store = new MemoryApps();
            var engine = new AppLockerTrack(store, new Programs(), state);
            var detected = new HashSet<string> { Present, Unconfirmed };
            Equal("UNMANAGED", engine.Apply(Student, "BLOCK", new[] { Absent }, Inventory(), detected).Status);
            Check(store.Writes == 0);
            Equal("APPLIED", engine.Apply(Student, "BLOCK", new[] { Present, Absent }, Inventory(), detected).Status);
            Equal(InstalledExe, store.Denied.Single());
            Equal("PARTIAL", engine.Apply(Student, "BLOCK", new[] { Present, Unconfirmed }, Inventory(), detected).Status);
            Equal("PENDING", engine.Apply(Student, "ALLOW", new[] { Unconfirmed }, Inventory(), detected).Status);
            Equal("CONFLICT", engine.Apply(Student, "BLOCK", new[] { Present }, new Dictionary<string, string> { { Present, ProtectedExe } }).Status);
            Equal("APPLIED", engine.Apply(Student, "BLOCK", new[] { Absent }, Inventory(), detected).Status);
            Check(AppLockerTrack.PolicyEqual(store.Local, AppLockerTrack.Empty()));
            Equal("APPLIED", engine.Apply(Student, "ALLOW", new[] { Absent }, Inventory(), detected).Status);
            Check(store.Allowed.SequenceEqual(new[] { ProtectedExe }));
        });
    }

    private static void AppLockerOrganization() {
        InState(state => {
            var store = new MemoryApps { External = true };
            var engine = new AppLockerTrack(store, new Programs(), state);
            Equal("CONFLICT", engine.Apply(Student, "ALLOW", new string[0], Inventory()).Status);
            Check(store.Writes == 0);
            store.External = false;
            store.EffectiveOverride = OrganizationPolicy();
            Equal("CONFLICT", engine.Apply(Student, "ALLOW", new string[0], Inventory()).Status);
            Check(store.Writes == 0);
            store.EffectiveOverride = null;
            Equal("APPLIED", engine.Apply(Student, "BLOCK", new[] { Present }, Inventory()).Status);
            store.Local.Add(OrganizationPolicy().Elements());
            store.External = true;
            Equal("CONFLICT", engine.Apply(Student, "BLOCK", new[] { Present }, Inventory()).Status);
            Check(AppLockerTrack.PolicyEqual(store.Local, OrganizationPolicy()));
        });
    }

    private static void AppLockerRollback() {
        InState(state => {
            var store = new MemoryApps { FailVerifyAfter = 1 };
            var engine = new AppLockerTrack(store, new Programs(), state);
            Equal("FAILED", engine.Apply(Student, "BLOCK", new[] { Present }, Inventory()).Status);
            Check(store.Writes == 2 && AppLockerTrack.PolicyEqual(store.Local, AppLockerTrack.Empty()) && state.Read("app-locker.xml") == null);
        });
    }

    private static void AppLockerRecovery() {
        InState(state => {
            var store = new MemoryApps { FailVerifyAfter = 1, FailRollback = true };
            var engine = new AppLockerTrack(store, new Programs(), state);
            Equal("PARTIAL", engine.Apply(Student, "BLOCK", new[] { Present }, Inventory()).Status);
            Check(state.Read("app-locker.xml").Element("Next") != null);
            store.FailRollback = false;
            Equal("APPLIED", engine.Apply(Student, "OFF", new string[0], null).Status);
            Check(AppLockerTrack.PolicyEqual(store.Local, AppLockerTrack.Empty()) && state.Read("app-locker.xml") == null);
        });
    }

    private static void AppLockerWaitsForRuntime() {
        InState(state => {
            var store = new MemoryApps { Runtime = AppLockerRuntime.Waiting };
            var engine = new AppLockerTrack(store, new Programs(), state);
            Equal("CONFIGURED", engine.Apply(Student, "BLOCK", new[] { Present }, Inventory()).Status);
            Check(store.Writes == 1 && state.Read("app-locker.xml").Element("Next") != null);
            store.Runtime = AppLockerRuntime.Loaded;
            engine = new AppLockerTrack(store, new Programs(), state);
            Equal("APPLIED", engine.Apply(Student, "BLOCK", new[] { Present }, Inventory()).Status);
            Check(store.Writes == 1 && state.Read("app-locker.xml").Element("Next") == null);
            store.Runtime = AppLockerRuntime.Waiting;
            Equal("PENDING", engine.Apply(Student, "OFF", new string[0], null).Status);
            Check(store.Writes == 2 && state.Read("app-locker.xml") != null);
            store.Runtime = AppLockerRuntime.Loaded;
            Equal("APPLIED", engine.Apply(Student, "OFF", new string[0], null).Status);
            Check(store.Writes == 3 && state.Read("app-locker.xml") == null);
        });
    }

    private static void AppLockerRestoreWaitsBeforeNewRules() {
        InState(state => {
            var store = new MemoryApps();
            var engine = new AppLockerTrack(store, new Programs(), state);
            Equal("APPLIED", engine.Apply(Student, "ALLOW", new[] { Present }, Inventory()).Status);
            store.Runtime = AppLockerRuntime.Waiting;
            Equal("PENDING", engine.Apply(Student, "OFF", new string[0], null).Status);
            XElement neutral = store.Local;
            Check(!neutral.Descendants().Any(rule => (string)rule.Attribute("Action") == "Deny"));
            Check(!AppLockerTrack.PolicyEqual(neutral, AppLockerTrack.Empty()));
            Equal("PENDING", engine.Apply(Student, "BLOCK", new[] { Present }, Inventory()).Status);
            Check(store.Writes == 2 && AppLockerTrack.PolicyEqual(store.Local, neutral));
            store.Runtime = AppLockerRuntime.Loaded;
            engine = new AppLockerTrack(store, new Programs(), state);
            Equal("PENDING", engine.Apply(Student, "BLOCK", new[] { Present }, Inventory()).Status);
            Check(store.Writes == 3 && state.Read("app-locker.xml") == null);
            Equal("APPLIED", engine.Apply(Student, "BLOCK", new[] { Present }, Inventory()).Status);
            Check(store.Writes == 4);
        });
    }

    private static void AppLockerRestorePreservesCompetingPolicy() {
        InState(state => {
            var store = new MemoryApps();
            var engine = new AppLockerTrack(store, new Programs(), state);
            Equal("APPLIED", engine.Apply(Student, "ALLOW", new[] { Present }, Inventory()).Status);
            store.Runtime = AppLockerRuntime.Waiting;
            Equal("PENDING", engine.Apply(Student, "OFF", new string[0], null).Status);
            XElement exe = store.Local.Elements("RuleCollection").First(c => (string)c.Attribute("Type") == "Exe");
            exe.Add(new XElement("FilePathRule", new XAttribute("Id", Guid.NewGuid()), new XAttribute("Name", "School rule")));
            Equal("CONFLICT", engine.Apply(Student, "OFF", new string[0], null).Status);
            Check(store.Writes == 2 && state.Read("app-locker.xml") != null);
            Check(store.Local.Descendants().Any(rule => (string)rule.Attribute("Name") == "School rule"));
        });
    }

    private static void AppLockerRuntimeRejects() {
        InState(state => {
            var store = new MemoryApps { Runtime = AppLockerRuntime.Rejected };
            var engine = new AppLockerTrack(store, new Programs(), state);
            Equal("FAILED", engine.Apply(Student, "BLOCK", new[] { Present }, Inventory()).Status);
            Check(store.Writes == 2 && state.Read("app-locker.xml") == null);
        });
    }

    private static XElement OrganizationPolicy() {
        return new XElement("AppLockerPolicy", new XAttribute("Version", "1"),
            new XElement("RuleCollection", new XAttribute("Type", "Script"), new XAttribute("EnforcementMode", "AuditOnly")));
    }

    private static Dictionary<string, string> Inventory() { return new Dictionary<string, string> { { Present, InstalledExe } }; }

    private static void InState(Action<PolicyFiles> test) {
        string dir = Path.Combine(Path.GetTempPath(), "DataForge-engine-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { test(new PolicyFiles(dir)); }
        finally { foreach (string path in Directory.GetFiles(dir)) File.Delete(path); Directory.Delete(dir); }
    }

    private static void Check(bool ok) { if (!ok) throw new InvalidOperationException("Assertion failed"); }
    private static void Equal(string expected, string actual) {
        if (expected != actual) throw new InvalidOperationException("Expected " + expected + ", found " + actual);
    }
    private static void Reject(Action operation) {
        try { operation(); } catch (ArgumentException) { return; }
        throw new InvalidOperationException("Unsafe policy input accepted");
    }

    private sealed class MemoryBrowser : IBrowserPolicy {
        internal readonly Dictionary<string, string> Values = new Dictionary<string, string>();
        internal readonly HashSet<string> Lists = new HashSet<string>();
        internal bool IsLoaded = true;
        internal bool Machine;
        internal int FailOn;
        internal bool FailureAfterWrite;
        private int changes;
        public bool Loaded { get { return IsLoaded; } }
        public bool Installed(string browser) { return browser == "Edge"; }
        public bool MachineConflict(string browser) { return Machine; }
        public Dictionary<string, string> Read(string browser) { return new Dictionary<string, string>(Values); }
        public ISet<string> ExistingLists(string browser) { return new HashSet<string>(Lists); }
        public bool RemoveEmptyList(string browser, string list) {
            if (!Values.Keys.Any(location => location.StartsWith(list + "/", StringComparison.Ordinal))) Lists.Remove(list);
            return true;
        }
        public bool Change(string browser, string location, string expected, string wanted) {
            Check(browser == "Edge");
            bool failing = ++changes == FailOn;
            if (failing && !FailureAfterWrite) return false;
            string current;
            bool exists = Values.TryGetValue(location, out current);
            if ((exists && current == null) || current != expected) return false;
            if (wanted == null) Values.Remove(location);
            else {
                Lists.Add(location.Split('/')[0]);
                Values[location] = wanted;
            }
            if (failing) throw new IOException("Failure after commit");
            return true;
        }
    }

    private sealed class MemoryApps : IAppLockerPolicy {
        internal XElement Local = AppLockerTrack.Empty();
        internal XElement EffectiveOverride;
        internal bool External;
        internal int Writes;
        internal int FailVerifyAfter = -1;
        internal bool FailRollback;
        internal AppLockerRuntime Runtime = AppLockerRuntime.Loaded;
        internal string[] Allowed;
        internal string[] Denied;
        private int verifies;
        public AppLockerSnapshot Read() {
            return new AppLockerSnapshot { Local = new XElement(Local), Effective = new XElement(EffectiveOverride ?? Local),
                Supported = true, IdentityRunning = true, ExternalManagement = External };
        }
        public XElement[] Hashes(string[] paths) {
            return paths.Select(path => new XElement("FileHashCondition", new XElement("FileHash", new XAttribute("Type", "SHA256"),
                new XAttribute("Data", "0x" + Present), new XAttribute("SourceFileName", Path.GetFileName(path))))).ToArray();
        }
        public bool Verify(XElement policy, string sid, string[] allowed, string[] denied, string maintenanceProbe) {
            Check(sid == Student && maintenanceProbe != null);
            Allowed = allowed;
            Denied = denied;
            return verifies++ != FailVerifyAfter;
        }
        public bool Replace(XElement expected, XElement next, bool activation) {
            if (!AppLockerTrack.PolicyEqual(expected, Local) || (!activation && FailRollback)) return false;
            Local = new XElement(next);
            Writes++;
            return true;
        }

        public AppLockerRuntime Refresh(XElement expected, bool activation, DateTime since, XElement displaced) {
            if (!AppLockerTrack.PolicyEqual(expected, Local)) return AppLockerRuntime.Waiting;
            return !activation && Runtime == AppLockerRuntime.Rejected ? AppLockerRuntime.Loaded : Runtime;
        }
    }

    private sealed class Programs : IPolicyPrograms {
        public string Resolve(string path) { return path == InstalledExe || path == ProtectedExe ? path : null; }
        public bool Protected(string path) { return path == ProtectedExe; }
        public string[] AllowExceptions() { return new[] { @"%WINDIR%\*" }; }
        public string[] Probes() { return new[] { ProtectedExe }; }
    }
}
