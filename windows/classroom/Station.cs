using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.ServiceProcess;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyVersion("1.1.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.1.0.0")]
[assembly: System.Reflection.AssemblyProduct("DataForge Classroom")]

namespace DataForge.Classroom {
    public sealed class Identity {
        public string site { get; set; }
        public string key { get; set; }
        public string pendingCode { get; set; }
    }
    public sealed class Offer {
        public string id { get; set; }
        public string room { get; set; }
        public int seat { get; set; }
        public string teacher { get; set; }
        public string ticket { get; set; }
        public string state { get; set; }
        public long expiresAt { get; set; }
        public long serverTime { get; set; }
    }
    public sealed class Pulse { public Offer offer { get; set; } }
    public sealed class Paired { public string room { get; set; } public int seat { get; set; } }
    public sealed class LocalView { public string status { get; set; } public Offer offer { get; set; } }

    internal static class Station {
        internal const string Version = "1.1.0";
        internal const string Pipe = "DataForge.Classroom.Student.v1";
        internal const string Root = @"SOFTWARE\DataForge\Classroom";
        internal static string Json(object value) { return new JavaScriptSerializer().Serialize(value); }
        internal static T Decode<T>(string json) { return new JavaScriptSerializer().Deserialize<T>(json); }

        internal static string Origin(string input) {
            Uri uri;
            if (!Uri.TryCreate(input, UriKind.Absolute, out uri) || uri.UserInfo.Length != 0 ||
                    uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                    !(uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback)))
                throw new ArgumentException("请输入网站的 HTTPS 根地址，例如 https://school.example.cn");
            return uri.GetLeftPart(UriPartial.Authority);
        }
        internal static string NewKey() {
            byte[] bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
        }
        internal static T Post<T>(string origin, string path, object body, string token) {
            var request = (HttpWebRequest)WebRequest.Create(Origin(origin) + path);
            request.Method = "POST";
            request.AllowAutoRedirect = false;
            request.Timeout = 5000; request.ReadWriteTimeout = 5000;
            request.ContentType = "application/json";
            if (token != null) request.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
            var bytes = Encoding.UTF8.GetBytes(Json(body));
            request.ContentLength = bytes.Length;
            using (var stream = request.GetRequestStream()) stream.Write(bytes,0,bytes.Length);
            using (var response = (HttpWebResponse)request.GetResponse()) {
                if ((int)response.StatusCode < 200 || (int)response.StatusCode >= 300)
                    throw new IOException("网站未接受请求，请核对 HTTPS 根地址。");
                if ((int)response.StatusCode == 204) return default(T);
                using (var reader = new StreamReader(response.GetResponseStream())) {
                    var json = new StringBuilder();
                    char[] buffer = new char[4096];
                    int count;
                    while ((count = reader.Read(buffer, 0, buffer.Length)) != 0) {
                        if (json.Length + count > 131072) throw new IOException("网站回复过大。");
                        json.Append(buffer, 0, count);
                    }
                    return Decode<T>(json.ToString());
                }
            }
        }
        internal static Identity ReadIdentity(string value) {
            using (var key = Registry.LocalMachine.OpenSubKey(Root + @"\Identity")) {
                var json = key == null ? null : key.GetValue(value) as string;
                return String.IsNullOrEmpty(json) ? null : Decode<Identity>(json);
            }
        }
        internal static SecurityIdentifier DeviceServiceSid() {
            using (var sha = SHA1.Create()) {
                byte[] hash = sha.ComputeHash(Encoding.Unicode.GetBytes(ClassroomWindowsService.Id.ToUpperInvariant()));
                return new SecurityIdentifier("S-1-5-80-" + String.Join("-", Array.ConvertAll(new[] {0,4,8,12,16},
                    offset => BitConverter.ToUInt32(hash, offset).ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }
        }
        internal static RegistrySecurity IdentitySecurity() {
            var acl = new RegistrySecurity();
            acl.SetAccessRuleProtection(true,false);
            foreach (var sid in new[] {new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null),
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null)})
                acl.AddAccessRule(new RegistryAccessRule(sid, RegistryRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new RegistryAccessRule(DeviceServiceSid(), RegistryRights.ReadKey, AccessControlType.Allow));
            return acl;
        }
        internal static void RestrictIdentityAcl() {
            using (var key = Registry.LocalMachine.OpenSubKey(Root + @"\Identity", RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.ChangePermissions))
                if (key != null) key.SetAccessControl(IdentitySecurity());
        }
        internal static string Website() {
            using (var root = Registry.LocalMachine.OpenSubKey(Root))
                return root == null ? null : root.GetValue("Website") as string;
        }
        internal static Paired Pair(string site, string code) {
            site = Origin(site);
            if (!System.Text.RegularExpressions.Regex.IsMatch(code, "^[A-Za-z0-9_-]{16}$"))
                throw new ArgumentException("请输入 16 位一次性配对码。");
            return PolicyHost.Locked(state => PairLocked(site, code, state));
        }
        private static Paired PairLocked(string site, string code, string state) {
            var acl = IdentitySecurity();
            using (var root = Registry.LocalMachine.CreateSubKey(Root))
            using (var key = root.CreateSubKey("Identity", RegistryKeyPermissionCheck.ReadWriteSubTree, acl)) {
                RestrictIdentityAcl();
                var previous = ReadIdentity("Connection");
                var next = ReadIdentity("Pending");
                if (next == null || next.site != site || next.pendingCode != code)
                    next = new Identity {site=site,key=NewKey(),pendingCode=code};
                if (previous != null && (previous.site != next.site || previous.key != next.key))
                    PolicyHost.RequireRestore(state);
                key.SetValue("Pending",Json(next));
                key.Flush();
                var result = Post<Paired>(site,"/api/classroom/device/pair",new {code=code,key=next.key},null);
                if (previous != null && previous.site != site) {
                    var settings = PolicyHost.Settings();
                    settings.studentSid = null;
                    settings.startAppIdentity = false;
                    settings.generation = Guid.NewGuid().ToString("D");
                    PolicyStore.Write("Settings", settings);
                }
                next.pendingCode = null;
                key.SetValue("Connection",Json(next));
                root.SetValue("Website",site);
                PolicyStore.WriteRequest(null);
                key.DeleteValue("Pending",false);
                key.Flush();
                return result;
            }
        }
        [STAThread] static int Main(string[] args) {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault;
            string operation = args.Length == 1 ? args[0] : "tray";
            if (operation == "service") {
                ServiceBase.Run(new ClassroomWindowsService());
                return 0;
            }
            if (operation == "policy-service") {
                if (!WindowsIdentity.GetCurrent().IsSystem) return 1;
                ServiceBase.Run(new PolicyHost());
                return 0;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (operation == "pair" || operation == "policy-admin") {
                if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) {
                    try {
                        Process.Start(new ProcessStartInfo(Application.ExecutablePath, operation) {UseShellExecute=true, Verb="runas"});
                    } catch (System.ComponentModel.Win32Exception e) { MessageBox.Show(e.Message,"DataForge"); }
                    return 0;
                }
                Application.Run(operation == "pair" ? (Form)new PairForm() : new PolicyAdminForm());
            } else if (operation == "tray") {
                bool first;
                using (var mutex = new System.Threading.Mutex(true, @"Local\DataForge.Classroom.Student", out first)) {
                    if (first) Application.Run(new StudentTray());
                }
            }
            return 0;
        }
    }
}
