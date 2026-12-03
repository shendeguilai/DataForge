using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace DataForge.Classroom {
    public sealed class ClassroomPolicy {
        public string AppsMode;
        public string WebMode;
        public IList<string> AppIds;
        public IList<string> Domains;
    }

    public sealed class PolicyResult {
        public string AppsStatus;
        public string WebStatus;
        public string Detail;
        public bool RestorationComplete;
    }

    public sealed class PolicyEngine {
        private PolicyEngine() { }

        public static PolicyResult Apply(string studentSid, string siteOrigin, ClassroomPolicy policy,
                                        IDictionary<string, string> installedPrograms, string stateDirectory,
                                        ISet<string> detectedAppIds = null) {
            if (policy == null) return Failed("网站没有提供有效的声明策略。");
            return Run(studentSid, siteOrigin, policy, installedPrograms, stateDirectory, detectedAppIds);
        }

        public static PolicyResult Restore(string studentSid, string stateDirectory) {
            return Run(studentSid, null, new ClassroomPolicy {
                AppsMode = "OFF", WebMode = "OFF", AppIds = new string[0], Domains = new string[0]
            }, new Dictionary<string, string>(), stateDirectory, null);
        }

        private static PolicyResult Run(string sid, string siteOrigin, ClassroomPolicy policy,
                                        IDictionary<string, string> inventory, string stateDirectory, ISet<string> detectedAppIds) {
            try {
                ValidateSid(sid);
                var state = new PolicyFiles(stateDirectory);
                using (var gate = new FileStream(state.PathFor("engine.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
                    var programs = new WindowsPolicyPrograms();
                    var apps = Guard(() => new AppLockerTrack(new WindowsAppLocker(state), programs, state)
                        .Apply(sid, policy.AppsMode, ValidateList(policy.AppIds, IsId), inventory, detectedAppIds));
                    var web = Guard(() => new BrowserTrack(new WindowsBrowserPolicy(sid, programs), state)
                        .Apply(sid, policy.WebMode, ValidateList(policy.Domains, IsDomain), siteOrigin));
                    return new PolicyResult { AppsStatus = apps.Status, WebStatus = web.Status,
                        RestorationComplete = policy.AppsMode == "OFF" && policy.WebMode == "OFF" &&
                            (apps.Status == "APPLIED" || apps.Status == "UNMANAGED") &&
                            web.Status != "FAILED" && !BrowserTrack.Browsers.Any(browser =>
                                File.Exists(state.PathFor(BrowserTrack.StateName(sid, browser)))),
                        Detail = "软件：" + apps.Detail + " 网站：" + web.Detail };
                }
            } catch (IOException) {
                return new PolicyResult { AppsStatus = "PENDING", WebStatus = "PENDING", Detail = "本机策略状态暂不可用，请稍后重试。" };
            } catch (Exception) {
                return Failed("本机学生账户或管理员策略状态无效。");
            }
        }

        private static TrackResult Guard(Func<TrackResult> operation) {
            try { return operation(); }
            catch (ArgumentException) { return new TrackResult("FAILED", "拒绝无效的规则声明。"); }
            catch (Exception) { return new TrackResult("FAILED", "无法读取或更新本机策略状态，请由本机管理员检查。"); }
        }

        private static PolicyResult Failed(string detail) {
            return new PolicyResult { AppsStatus = "FAILED", WebStatus = "FAILED", Detail = detail };
        }

        private static void ValidateSid(string value) {
            if (value == null || !Regex.IsMatch(value, @"\AS-1-5-21-\d+-\d+-\d+-\d+\z", RegexOptions.CultureInvariant))
                throw new ArgumentException("Expected the locally selected standard local user SID.");
            var sid = new SecurityIdentifier(value);
            if (sid.Value != value || sid.IsWellKnown(WellKnownSidType.AccountAdministratorSid) ||
                sid.IsWellKnown(WellKnownSidType.AccountGuestSid)) throw new ArgumentException("Invalid student SID.");
        }

        internal static void ValidateMode(string mode) {
            if (mode != "OFF" && mode != "ALLOW" && mode != "BLOCK") throw new ArgumentException("Unknown policy mode.");
        }

        internal static bool IsId(string value) {
            return value != null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
        }

        internal static bool IsDomain(string value) {
            if (String.IsNullOrEmpty(value) || value.Length > 253) return false;
            string[] labels = value.Split('.');
            return labels.Length >= 2 && Regex.IsMatch(labels[labels.Length - 1], "[a-z]", RegexOptions.CultureInvariant) &&
                labels.All(label => Regex.IsMatch(label, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant));
        }

        internal static string[] ValidateList(IList<string> entries, Func<string, bool> valid) {
            if (entries == null || entries.Count > 256 || entries.Any(entry => !valid(entry))) throw new ArgumentException("Invalid policy entries.");
            return entries.Distinct(StringComparer.Ordinal).OrderBy(entry => entry, StringComparer.Ordinal).ToArray();
        }

        internal static string OriginFilter(string origin) {
            Uri uri;
            if (origin == null || !Uri.TryCreate(origin, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.Port < 1 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 ||
                !Regex.IsMatch(origin, @"\Ahttps://[a-zA-Z0-9.-]+(?::[0-9]{1,5})?/?\z", RegexOptions.CultureInvariant))
                throw new ArgumentException("Expected the local HTTPS site origin.");
            string host;
            if (uri.HostNameType == UriHostNameType.Dns && IsDomain(uri.IdnHost)) host = "." + uri.IdnHost;
            else if (uri.HostNameType == UriHostNameType.IPv4) {
                string originalHost = origin.Substring("https://".Length).Split(':', '/')[0];
                IPAddress address;
                if (!IPAddress.TryParse(originalHost, out address) || originalHost != address.ToString())
                    throw new ArgumentException("Expected a canonical IPv4 site origin.");
                host = originalHost;
            } else throw new ArgumentException("Expected a DNS or IPv4 site origin.");
            return "https://" + host + ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    internal sealed class TrackResult {
        internal readonly string Status;
        internal readonly string Detail;
        internal TrackResult(string status, string detail) { Status = status; Detail = detail; }
    }

    internal sealed class PolicyFiles {
        private readonly string directory;

        internal PolicyFiles(string directory) {
            if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory)) throw new ArgumentException("Missing private policy directory.");
            this.directory = Path.GetFullPath(directory);
            for (var folder = new DirectoryInfo(this.directory); folder != null; folder = folder.Parent) {
                if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Unexpected policy directory link.");
            }
        }

        internal string PathFor(string name) { return Path.Combine(directory, name); }

        internal XElement Read(string name) {
            string path = PathFor(name);
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
        }

        internal void Write(string name, XElement document) {
            string path = PathFor(name);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    document.Save(file, SaveOptions.DisableFormatting);
                    file.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            } finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        internal void Remove(string name) { File.Delete(PathFor(name)); }

        internal static XElement Parse(string document) {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 8 * 1024 * 1024, IgnoreComments = true };
            using (var stringReader = new StringReader(document))
            using (var reader = XmlReader.Create(stringReader, settings)) return XElement.Load(reader);
        }
    }
}
