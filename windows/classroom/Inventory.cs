using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DataForge.Classroom {
    public sealed class InstalledApp {
        public string id { get; set; }
        public string name { get; set; }
        public string publisher { get; set; }
        public string version { get; set; }
        public bool controllable { get; set; }
    }

    public sealed class PortableApp {
        public string name { get; set; }
        public string path { get; set; }
    }

    internal sealed class AppInventory {
        internal InstalledApp[] Items;
        internal IDictionary<string,string> Programs;
    }

    internal static class Inventory {
        private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string UserUninstall32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static readonly Regex Space = new Regex(@"\s+");
        private static readonly Regex PathInMetadata = new Regex(@"(?:[A-Za-z]:[\\/]|\\\\|%[^%]+%[\\/]|file://)", RegexOptions.IgnoreCase);
        private static readonly Regex DisplayIcon = new Regex("^\\s*(?:\"(?<path>[^\"]+\\.exe)\"|(?<path>[^\",]+\\.exe))(?:\\s*,\\s*-?\\d+)?\\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex ExcludedExecutable = new Regex(@"^(?:unins|uninstall|setup|update|msiexec|maintenancetool|crash|install)", RegexOptions.IgnoreCase);
        private static readonly Regex AppNameSuffix = new Regex(@"(?:\s+v?\d+(?:[. ]\d+)*|\s*\((?:x86|x64|64-bit|32-bit)\)|\s+(?:x86|x64|64-bit|32-bit))$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static string Hash(string text) {
            using (var hash = SHA256.Create()) {
                var result = new StringBuilder(64);
                foreach (byte value in hash.ComputeHash(Utf8.GetBytes(text))) result.Append(value.ToString("x2"));
                return result.ToString();
            }
        }

        internal static string Metadata(string raw, int limit) {
            if (String.IsNullOrWhiteSpace(raw) || PathInMetadata.IsMatch(raw)) return "";
            var clean = new StringBuilder();
            for (int i = 0; i < raw.Length && clean.Length < limit; i++) {
                char c = raw[i];
                if (Char.IsControl(c)) clean.Append(' ');
                else if (Char.IsHighSurrogate(c)) {
                    if (i + 1 < raw.Length && Char.IsLowSurrogate(raw[i+1]) && clean.Length + 2 <= limit)
                        clean.Append(c).Append(raw[++i]);
                } else if (!Char.IsLowSurrogate(c)) clean.Append(c);
            }
            return Space.Replace(clean.ToString().Trim(), " ");
        }

        private static string Canonical(string text) {
            return Space.Replace(text.Normalize(NormalizationForm.FormKC).Trim(), " ").ToUpperInvariant();
        }

        private static string NameKey(string text) {
            string stripped = text.Trim();
            while (true) {
                string next = AppNameSuffix.Replace(stripped, "").Trim();
                if (next.Length == 0 || next == stripped) break;
                stripped = next;
            }
            return String.Concat(Canonical(stripped).Where(Char.IsLetterOrDigit));
        }

        private static bool Privileged(SecurityIdentifier sid) {
            return sid != null && (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.Value == TrustedInstaller);
        }

        internal static bool ProtectedObject(FileSystemSecurity security, bool volumeRoot) {
            if (!Privileged((SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier)))) return false;
            var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
            if (descriptor.DiscretionaryAcl == null) return false;
            uint changes = (uint)(FileSystemRights.WriteData | FileSystemRights.WriteExtendedAttributes |
                FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);
            changes |= 0x50000000u; // GENERIC_ALL and GENERIC_WRITE.
            if (!volumeRoot) changes |= (uint)FileSystemRights.AppendData;
            foreach (GenericAce ace in descriptor.DiscretionaryAcl) {
                if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
                var rule = ace as QualifiedAce;
                if (rule != null && rule.AceQualifier == AceQualifier.AccessAllowed &&
                    (unchecked((uint)rule.AccessMask) & changes) != 0 && !Privileged(rule.SecurityIdentifier)) return false;
            }
            return true;
        }

        internal static string ProtectedExecutable(string input) {
            try {
                if (String.IsNullOrWhiteSpace(input) || input.Length > 259 ||
                    input.Length < 4 || input[1] != ':' || input[2] != '\\' ||
                    !Char.IsLetter(input[0]) || input.IndexOf(':', 2) >= 0 ||
                    input.IndexOfAny(new[] { '/', '*', '?', '%', '[', ']', '"', '<', '>', '|' }) >= 0 || input.Any(Char.IsControl)) return null;
                string path = Path.GetFullPath(input);
                if (!String.Equals(path, input, StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)) return null;
                string root = Path.GetPathRoot(path);
                var drive = new DriveInfo(root);
                if (drive.DriveType != DriveType.Fixed || !String.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) return null;
                string parent = root;
                if (!ProtectedDirectory(parent, true)) return null;
                string[] parts = path.Substring(root.Length).Split('\\');
                for (int i = 0; i < parts.Length - 1; i++) {
                    parent = Path.Combine(parent, parts[i]);
                    if (!ProtectedDirectory(parent, false)) return null;
                }
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                    !ProtectedObject(File.GetAccessControl(path, AccessControlSections.Owner | AccessControlSections.Access), false)) return null;
                using (var executable = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                    if (executable.ReadByte() != 'M' || executable.ReadByte() != 'Z') return null;
                }
                return path;
            } catch (Exception) { return null; }
        }

        internal static bool ProtectedDirectory(string path, bool volumeRoot) {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory &&
                ProtectedObject(Directory.GetAccessControl(path, AccessControlSections.Owner | AccessControlSections.Access), volumeRoot);
        }

        internal static bool ProtectedDirectoryChain(string path) {
            for (var directory = new DirectoryInfo(path); directory != null; directory=directory.Parent)
                if (!ProtectedDirectory(directory.FullName, directory.Parent == null)) return false;
            return true;
        }

        private static string Value(RegistryKey key, string name) {
            return key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }

        internal static string ManagedExecutable(string input) {
            return ManagedExecutable(input, new WindowsPolicyPrograms());
        }

        private static string ManagedExecutable(string input, WindowsPolicyPrograms programs) {
            try {
                string trusted = ProtectedExecutable(input);
                string resolved = trusted == null ? null : programs.Resolve(trusted);
                return resolved == null || programs.Protected(resolved) ? null : resolved;
            } catch (Exception) { return null; }
        }

        private static string DetectExecutable(string icon, string name, WindowsPolicyPrograms programs) {
            if (String.IsNullOrWhiteSpace(icon) || icon.Length > 512) return null;
            Match match = DisplayIcon.Match(Environment.ExpandEnvironmentVariables(icon));
            if (!match.Success) return null;
            string path = match.Groups["path"].Value;
            bool inProgramFiles = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }.Any(root =>
                root.Length != 0 && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase));
            if (!inProgramFiles) return null;
            string fileName = Path.GetFileNameWithoutExtension(path);
            if (ExcludedExecutable.IsMatch(fileName)) return null;
            path = ManagedExecutable(path, programs);
            if (path == null) return null;
            string appKey = NameKey(name);
            if (appKey.Length == 0) return null;
            if (appKey == NameKey(fileName)) return path;
            var appDescription = FileVersionInfo.GetVersionInfo(path);
            return appKey == NameKey(appDescription.ProductName ?? "") && appKey == NameKey(appDescription.FileDescription ?? "")
                ? path : null;
        }

        private static void Read(RegistryKey root, string subkey, bool machine,
                IDictionary<string,InstalledApp> apps, IDictionary<string,HashSet<string>> paths, WindowsPolicyPrograms programs) {
            using (var uninstall = root.OpenSubKey(subkey)) {
                if (uninstall == null) return;
                foreach (string entry in uninstall.GetSubKeyNames().OrderBy(value => value, StringComparer.Ordinal)) {
                    try {
                        using (var key = uninstall.OpenSubKey(entry)) {
                            if (key == null || Object.Equals(key.GetValue("SystemComponent"), 1)) continue;
                            string name = Metadata(Value(key, "DisplayName"), 240);
                            if (name.Length == 0) continue;
                            string publisher = Metadata(Value(key, "Publisher"), 240);
                            string version = Metadata(Value(key, "DisplayVersion"), 120);
                            string id = Hash(Canonical(name) + "\0" + Canonical(publisher));
                            InstalledApp app;
                            if (!apps.TryGetValue(id, out app)) {
                                app = new InstalledApp { id=id, name=name, publisher=publisher, version=version };
                                apps.Add(id, app);
                            } else if (app.version.Length == 0) app.version = version;
                            if (!machine) continue;
                            string path = DetectExecutable(Value(key, "DisplayIcon"), name, programs);
                            if (path == null) continue;
                            HashSet<string> detected;
                            if (!paths.TryGetValue(id, out detected)) {
                                detected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                paths.Add(id, detected);
                            }
                            detected.Add(path);
                        }
                    } catch (Exception) { /* Ignore invalid or inaccessible uninstall records. */ }
                }
            }
        }

        internal static AppInventory Scan(string studentSid, PortableApp[] portable) {
            var apps = new Dictionary<string,InstalledApp>(StringComparer.Ordinal);
            var candidates = new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
            var inspector = new WindowsPolicyPrograms();
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 }) {
                using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    Read(machine, Uninstall, true, apps, candidates, inspector);
            }
            if (!String.IsNullOrEmpty(studentSid)) {
                using (var student = Registry.Users.OpenSubKey(studentSid)) {
                    if (student != null) {
                        Read(student, Uninstall, false, apps, candidates, inspector);
                        Read(student, UserUninstall32, false, apps, candidates, inspector);
                    }
                }
            }
            foreach (var item in portable ?? new PortableApp[0]) {
                if (item == null) continue;
                string name = Metadata(item.name, 240);
                if (name.Length == 0) continue;
                const string publisher = "本机管理员";
                string id = Hash(Canonical(name) + "\0" + Canonical(publisher));
                apps[id] = new InstalledApp {id=id,name=name,publisher=publisher,version=""};
                string path = ManagedExecutable(item.path, inspector);
                if (path != null) candidates[id] = new HashSet<string>(new[] { path }, StringComparer.OrdinalIgnoreCase);
            }
            var programs = new Dictionary<string,string>(StringComparer.Ordinal);
            var items = new List<InstalledApp>();
            int bytes = 0;
            foreach (var app in apps.Values.OrderBy(app => app.name, StringComparer.OrdinalIgnoreCase).ThenBy(app => app.id, StringComparer.Ordinal)) {
                HashSet<string> paths;
                app.controllable = candidates.TryGetValue(app.id, out paths) && paths.Count == 1;
                bytes += Utf8.GetByteCount(Station.Json(app)) + 1;
                if (items.Count == 1024 || bytes > 900000) break;
                items.Add(app);
                if (app.controllable) programs.Add(app.id, paths.Single());
            }
            return new AppInventory { Items=items.ToArray(), Programs=programs };
        }
    }
}
