using System;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;

namespace DataForge.Classroom {
    internal sealed class ClassroomWindowsService : ServiceBase {
        internal const string Id = "DataForgeClassroom";
        private readonly object gate = new object();
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private volatile bool stopping;
        private readonly PolicySync policySync = new PolicySync();
        private bool locked, connected;
        private string desktop, status = "等待设备配对";
        private DateTime lastPoll, lastReply, offerEnds;
        private Offer offer;
        private NamedPipeServerStream listening;
        private Thread worker;

        [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("kernel32.dll", SetLastError=true)] private static extern bool GetNamedPipeClientSessionId(
            Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint session);

        internal ClassroomWindowsService() {
            ServiceName = Id;
            CanHandleSessionChangeEvent = true; CanHandlePowerEvent = true; CanShutdown = true;
        }
        protected override void OnStart(string[] args) {
            stopping = false;
            worker = new Thread(HeartbeatLoop) {IsBackground=true}; worker.Start();
            new Thread(PipeLoop) {IsBackground=true}.Start();
            policySync.Start();
        }
        protected override void OnShutdown() { OnStop(); }
        protected override void OnStop() {
            stopping = true;
            lock (gate) { connected = false; desktop = null; offer = null; if (listening != null) listening.Dispose(); }
            wake.Set();
            policySync.Stop();
            if (worker != null) worker.Join(6500);
        }
        private void ResetDesktop() {
            desktop = connected && !locked ? Guid.NewGuid().ToString("N") : null;
            offer = null;
            wake.Set();
        }
        protected override void OnSessionChange(SessionChangeDescription change) {
            lock (gate) {
                switch (change.Reason) {
                    case SessionChangeReason.SessionLock:
                    case SessionChangeReason.SessionLogoff:
                    case SessionChangeReason.ConsoleDisconnect:
                        locked = true; ResetDesktop(); break;
                    case SessionChangeReason.SessionUnlock:
                    case SessionChangeReason.SessionLogon:
                    case SessionChangeReason.ConsoleConnect:
                        locked = false; ResetDesktop(); break;
                }
            }
        }
        protected override bool OnPowerEvent(PowerBroadcastStatus change) {
            lock (gate) {
                if (change == PowerBroadcastStatus.Suspend) { locked = true; ResetDesktop(); }
                if (change == PowerBroadcastStatus.ResumeAutomatic || change == PowerBroadcastStatus.ResumeSuspend) {
                    locked = false; ResetDesktop();
                }
            }
            return true;
        }
        private void HeartbeatLoop() {
            string sentDesktop = null, sentKey = null;
            DateTime next = DateTime.MinValue;
            while (true) {
                bool final = stopping;
                Identity identity = null;
                try {
                    string local;
                    lock (gate) {
                        if (desktop != null && DateTime.UtcNow-lastPoll > TimeSpan.FromSeconds(10)) {
                            connected = false; ResetDesktop();
                        }
                        local = final ? null : desktop;
                    }
                    identity = Station.ReadIdentity("Connection");
                    if (identity != null && (final || DateTime.UtcNow >= next || local != sentDesktop || sentKey != identity.key)) {
                        var reply = Station.Post<Pulse>(identity.site, "/api/classroom/device/heartbeat",
                            new {version=Station.Version,desktop=local},identity.key);
                        sentDesktop = local; sentKey = identity.key;
                        next = DateTime.UtcNow.AddSeconds(30);
                        lock (gate) {
                            if (desktop == local) {
                                offer = reply.offer; lastReply = DateTime.UtcNow;
                                if (offer != null) offerEnds = lastReply.AddMilliseconds(offer.expiresAt - offer.serverTime);
                            }
                            status = "设备已连接 DataForge";
                        }
                    }
                } catch (Exception error) {
                    var connectionError = error as WebException;
                    var response = connectionError == null ? null : connectionError.Response as HttpWebResponse;
                    if (response != null) {
                        if (identity != null && (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden))
                            policySync.HeartbeatRevoked(identity);
                        response.Dispose();
                    }
                    lock (gate) { status = "网站连接失败或设备凭据已撤销"; offer = null; }
                    next = DateTime.UtcNow.AddSeconds(5);
                    // Retry on the normal wake cycle. The local UI never receives a long-lived device key.
                    sentDesktop = null; sentKey = null;
                    if (!final && !stopping) wake.WaitOne(3000);
                }
                if (final) return;
                wake.WaitOne(2000);
            }
        }
        private void PipeLoop() {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
                PipeAccessRights.FullControl,AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid,null),
                PipeAccessRights.ReadWrite,AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,PipeAccessRights.FullControl,AccessControlType.Allow));
            while (!stopping) {
                try {
                    using (var pipe = new NamedPipeServerStream(Station.Pipe,PipeDirection.InOut,1,
                            PipeTransmissionMode.Byte,PipeOptions.Asynchronous,4096,8192,security)) {
                        lock (gate) { if (stopping) return; listening = pipe; }
                        pipe.WaitForConnection();
                        uint session;
                        if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle,out session) || session != WTSGetActiveConsoleSessionId()) continue;
                        using (var writer = new StreamWriter(pipe,new UTF8Encoding(false),1024,true) {AutoFlush=true}) {
                            int command;
                            while (!stopping && (command=pipe.ReadByte()) != -1) {
                                if ((command != '?' && command != 'X') || session != WTSGetActiveConsoleSessionId()) break;
                                LocalView view;
                                lock (gate) {
                                    lastPoll = DateTime.UtcNow;
                                    if (!connected || command == 'X') {connected = true; ResetDesktop();}
                                    bool fresh = lastPoll-lastReply < TimeSpan.FromSeconds(35) && lastPoll < offerEnds;
                                    view = new LocalView {status=status,offer=locked || !fresh ? null : offer};
                                }
                                writer.WriteLine(Station.Json(view));
                            }
                        }
                    }
                } catch (Exception) { if (!stopping) Thread.Sleep(500); }
                finally {
                    lock (gate) { listening = null; connected = false; ResetDesktop(); }
                }
            }
        }
    }
}
