using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DataForge.Classroom {
    internal sealed class WindowsAppLocker : IAppLockerPolicy {
        private readonly PolicyFiles files;
        internal static readonly string Installation = Path.GetDirectoryName(typeof(WindowsAppLocker).Assembly.Location);
        private readonly string script = Path.Combine(Installation, "ClassroomAppLocker.ps1");
        internal WindowsAppLocker(PolicyFiles files) { this.files = files; }

        public AppLockerSnapshot Read() {
            if (!File.Exists(script)) return new AppLockerSnapshot { UnavailableDetail = "本机缺少已安装的 AppLocker 组件。" };
            XElement result;
            try { result = Invoke("Read", new XElement("Read")); }
            catch (AppLockerScriptPolicyException) {
                return new AppLockerSnapshot { UnavailableDetail = "本机 PowerShell 签名或执行策略阻止了 AppLocker 组件，请联系本机管理员。" };
            }
            if (result.Name != "AppLockerSnapshot") throw new InvalidDataException("Unexpected AppLocker response.");
            var snapshot = new AppLockerSnapshot { Supported = Flag(result, "supported"), IdentityRunning = Flag(result, "identityRunning"),
                ExternalManagement = Flag(result, "externalManagement") };
            if (snapshot.Supported) {
                snapshot.Local = result.Element("Local").Element("AppLockerPolicy");
                snapshot.Effective = result.Element("Effective").Element("AppLockerPolicy");
            }
            return snapshot;
        }

        public XElement[] Hashes(string[] paths) {
            var result = Invoke("Hashes", Paths("Paths", paths));
            if (result.Name != "Hashes") throw new InvalidDataException("Unexpected AppLocker file hashes.");
            return result.Elements("FileHashCondition").ToArray();
        }

        public bool Verify(XElement policy, string sid, string[] allowed, string[] denied, string maintenanceProbe) {
            var request = new XElement("Verification", new XAttribute("sid", sid), new XAttribute("maintenanceProbe", maintenanceProbe ?? ""),
                new XElement("Policy", policy), Paths("Allowed", allowed), Paths("Denied", denied));
            return Flag(Invoke("Verify", request), "ok");
        }

        public bool Replace(XElement expected, XElement next, bool activation) {
            return Flag(Invoke("Replace", new XElement("Replacement", new XAttribute("activation", activation ? "true" : "false"),
                new XElement("Expected", expected), new XElement("Next", next))), "ok");
        }

        public AppLockerRuntime Refresh(XElement expected, bool activation, DateTime since, XElement displaced) {
            var response = Invoke("Refresh", new XElement("Refresh", new XAttribute("activation", activation ? "true" : "false"),
                new XAttribute("since", XmlConvert.ToString(since, XmlDateTimeSerializationMode.Utc)),
                new XElement("Expected", expected), displaced == null ? null : new XElement("Displaced", displaced)));
            switch ((string)response.Attribute("runtime")) {
                case "loaded": return AppLockerRuntime.Loaded;
                case "rejected": return AppLockerRuntime.Rejected;
                default: return AppLockerRuntime.Waiting;
            }
        }

        private XElement Invoke(string operation, XElement request) {
            string name = "applocker-" + Guid.NewGuid().ToString("N");
            string requestFile = files.PathFor(name + "-request.xml");
            string responseFile = files.PathFor(name + "-response.xml");
            files.Write(name + "-request.xml", request);
            try {
                string powerShell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                // The elevated adapter is a fixed installed script. All policy data travels through the private XML file.
                string arguments = "-NoLogo -NoProfile -NonInteractive -File " + Quote(script) +
                    " -Operation " + operation + " -Request " + Quote(requestFile) + " -Response " + Quote(responseFile);
                var start = new ProcessStartInfo(powerShell, arguments) { UseShellExecute = false, CreateNoWindow = true,
                    WorkingDirectory = Environment.SystemDirectory, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var process = Process.Start(start)) {
                    bool policyBlocked = false;
                    process.ErrorDataReceived += (sender, error) => {
                        if (error.Data != null && (error.Data.Contains("PSSecurityException") || error.Data.Contains("UnauthorizedAccess")))
                            policyBlocked = true;
                    };
                    process.StandardInput.Close();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    if (!process.WaitForExit(30000)) {
                        try { process.Kill(); process.WaitForExit(2000); } catch (InvalidOperationException) { }
                        throw new IOException("AppLocker command timed out.");
                    }
                    process.WaitForExit();
                    if (process.ExitCode != 0) {
                        if (policyBlocked) throw new AppLockerScriptPolicyException();
                        throw new IOException("AppLocker command failed.");
                    }
                }
                var response = files.Read(name + "-response.xml");
                if (response == null) throw new IOException("AppLocker did not return a response.");
                return response;
            } finally {
                files.Remove(name + "-request.xml");
                files.Remove(name + "-response.xml");
            }
        }

        private static string Quote(string argument) {
            if (argument.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0 || argument.EndsWith("\\", StringComparison.Ordinal))
                throw new ArgumentException("Unexpected fixed adapter argument.");
            return "\"" + argument + "\"";
        }

        private static XElement Paths(string name, IEnumerable<string> paths) { return new XElement(name, paths.Select(path => new XElement("Path", path))); }
        private static bool Flag(XElement value, string name) { return (string)value.Attribute(name) == "true"; }
        private sealed class AppLockerScriptPolicyException : IOException { }
    }

    internal sealed class WindowsPolicyPrograms : IPolicyPrograms {
        private readonly string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        private readonly string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        private readonly string[] programFiles = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }.Where(path => !String.IsNullOrEmpty(path)).Distinct().ToArray();
        private readonly string station = Path.Combine(WindowsAppLocker.Installation, "Station.exe");
        private string[] securityRoots;
        private HashSet<string> securityImages;
        private HashSet<string> serviceImages;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

        public string Resolve(string path) {
            if (!ValidPath(path)) return null;
            try {
                string fullPath = Path.GetFullPath(path);
                if (!String.Equals(fullPath, path, StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) ||
                    new DriveInfo(Path.GetPathRoot(fullPath)).DriveType != DriveType.Fixed) return null;
                using (var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                    var final = new StringBuilder(32768);
                    uint size = GetFinalPathNameByHandle(file.SafeFileHandle, final, (uint)final.Capacity, 0);
                    if (size == 0 || size >= final.Capacity || !final.ToString().StartsWith(@"\\?\", StringComparison.Ordinal)) return null;
                    string resolved = final.ToString().Substring(4);
                    return ValidPath(resolved) && String.Equals(Path.GetExtension(resolved), ".exe", StringComparison.OrdinalIgnoreCase) &&
                        new DriveInfo(Path.GetPathRoot(resolved)).DriveType == DriveType.Fixed ? resolved : null;
                }
            } catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        private static bool ValidPath(string path) {
            return path != null && Regex.IsMatch(path, @"\A[A-Za-z]:\\[^:/\\]+(?:\\[^:/\\]+)*\z", RegexOptions.CultureInvariant) &&
                path.IndexOfAny(new[] { '*', '?', '%', '[', ']', '"', '<', '>', '|' }) < 0 && !path.Any(Char.IsControl);
        }

        internal string Browser(string browser) {
            string relative = browser == "Edge" ? @"Microsoft\Edge\Application\msedge.exe" : @"Google\Chrome\Application\chrome.exe";
            return programFiles.Select(root => Resolve(Path.Combine(root, relative))).FirstOrDefault(path => path != null);
        }

        public bool Protected(string path) {
            return Under(path, windows) || Under(path, WindowsAppLocker.Installation) || BrowserFolders().Any(folder => Under(path, folder)) ||
                SecurityFolders().Any(folder => Under(path, folder)) || Services().Contains(path) ||
                // These suite binaries may have been registered using a URI in Security Center.
                new[] { "MsMpEng.exe", "MsSense.exe", "SenseIR.exe", "SecurityHealthService.exe", "SecurityHealthSystray.exe", "MpCmdRun.exe" }
                    .Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        }

        public string[] AllowExceptions() {
            string[] roots = SecurityFolders();
            var candidatePaths = new[] { station }.Concat(BrowserTrack.Browsers.Select(Browser)).Concat(securityImages)
                .Concat(Services().Where(path => roots.Any(folder => Under(path, folder))));
            return new[] { @"%WINDIR%\*" }.Concat(candidatePaths.Where(TrustedExecutable))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public string[] Probes() {
            return new[] { Resolve(Path.Combine(windows, "explorer.exe")), Resolve(station) }.Concat(BrowserTrack.Browsers.Select(Browser))
                .Where(path => path != null).ToArray();
        }

        private IEnumerable<string> BrowserFolders() {
            foreach (string browser in BrowserTrack.Browsers) {
                string path = Browser(browser);
                if (path != null) yield return Path.GetDirectoryName(path);
            }
        }

        private HashSet<string> Services() {
            if (serviceImages == null) {
                serviceImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services")) {
                    foreach (string name in services.GetSubKeyNames()) {
                        using (var key = services.OpenSubKey(name)) {
                            string path = key == null ? null : CommandFile(key.GetValue("ImagePath") as string);
                            if (path != null) serviceImages.Add(path);
                        }
                    }
                }
            }
            return serviceImages;
        }

        private string[] SecurityFolders() {
            if (securityRoots != null) return securityRoots;
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            securityImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in programFiles) {
                foreach (string folder in new[] { "Windows Defender", "Windows Defender Advanced Threat Protection", "Microsoft Security Client" })
                    roots.Add(Path.Combine(root, folder));
            }
            // The Defender engine platform subfolder is serviced independently of Windows updates.
            roots.Add(Path.Combine(programData, @"Microsoft\Windows Defender\Platform"));
            foreach (string securityClass in new[] { "AntiVirusProduct", "FirewallProduct", "AntiSpywareProduct" }) {
                try {
                    using (var query = new ManagementObjectSearcher(@"root\SecurityCenter2",
                        "SELECT pathToSignedProductExe, pathToSignedReportingExe FROM " + securityClass)) {
                        query.Options.Timeout = TimeSpan.FromSeconds(2);
                        using (var entries = query.Get()) {
                            foreach (ManagementObject entry in entries) using (entry) {
                                foreach (string field in new[] { "pathToSignedProductExe", "pathToSignedReportingExe" }) {
                                    string path = CommandFile(entry[field] as string);
                                    if (path == null) continue;
                                    securityImages.Add(path);
                                    string folder = Path.GetDirectoryName(path);
                                    if (programFiles.Any(root => Under(folder, root))) roots.Add(folder);
                                }
                            }
                        }
                    }
                } catch (ManagementException) { }
                catch (UnauthorizedAccessException) { }
                catch (COMException) { }
            }
            securityRoots = roots.Where(root => Directory.Exists(root) && ValidPath(root)).OrderBy(root => root, StringComparer.OrdinalIgnoreCase).ToArray();
            return securityRoots;
        }

        private bool TrustedExecutable(string path) {
            if (path == null || !String.Equals(path, Resolve(path), StringComparison.OrdinalIgnoreCase)) return false;
            string anchor = programFiles.Concat(new[] { Path.Combine(programData, @"Microsoft\Windows Defender\Platform") })
                .FirstOrDefault(root => Under(path, root));
            if (anchor == null) return false;
            try {
                const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
                var exe = new FileInfo(path);
                if ((exe.Attributes & FileAttributes.ReparsePoint) != 0 || !AdministrativelyControlled(exe.GetAccessControl(sections))) return false;
                for (var folder = exe.Directory; folder != null; folder = folder.Parent) {
                    if ((folder.Attributes & FileAttributes.ReparsePoint) != 0 || !AdministrativelyControlled(folder.GetAccessControl(sections))) return false;
                    if (folder.FullName.Equals(anchor, StringComparison.OrdinalIgnoreCase)) return true;
                }
            } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            return false;
        }

        private static bool AdministrativelyControlled(FileSystemSecurity security) {
            if (!TrustedPrincipal(security.GetOwner(typeof(SecurityIdentifier)))) return false;
            const FileSystemRights mutable = FileSystemRights.WriteData | FileSystemRights.AppendData |
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            return !security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
                rule.AccessControlType == AccessControlType.Allow && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (rule.FileSystemRights & mutable) != 0 && !TrustedPrincipal(rule.IdentityReference));
        }

        private static bool TrustedPrincipal(IdentityReference identity) {
            if (identity == null) return false;
            string value = identity.Value;
            return value == "S-1-5-18" || value == "S-1-5-32-544" || value == "S-1-3-4" ||
                value.StartsWith("S-1-5-80-", StringComparison.Ordinal);
        }

        private string CommandFile(string command) {
            if (String.IsNullOrEmpty(command)) return null;
            Match path = Regex.Match(Environment.ExpandEnvironmentVariables(command).Trim(), @"\A\""?(?<path>[A-Za-z]:\\[^\r\n\""]+?\.exe)(?:\""|\s|\z)", RegexOptions.IgnoreCase);
            return path.Success ? Resolve(path.Groups["path"].Value) : null;
        }

        private static bool Under(string path, string root) {
            return !String.IsNullOrEmpty(root) && path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }
    }
}
