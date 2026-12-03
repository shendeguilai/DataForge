"""A loopback classroom fixture for the disposable Windows installation test."""
import json
import os
import pathlib
import ssl
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from html import escape
from urllib.parse import parse_qs, urlsplit

lab=pathlib.Path(sys.argv[1])
gate=threading.Lock()
def load(name, default):
    path = lab / name
    return json.loads(path.read_text(encoding="utf-8-sig")) if path.exists() else default


credential = load("credential.json", None)
last = load("snapshot.json", {})
def save(name, doc):
    path=lab/name
    temp=path.with_suffix('.tmp')
    temp.write_text(json.dumps(doc,ensure_ascii=True),encoding='utf-8')
    for i in range(50):
        try: os.replace(temp,path); return
        except PermissionError:
            if i==49: raise
            time.sleep(.04)
class Handler(BaseHTTPRequestHandler):
    def log_message(self,*args): pass
    def reply(self,status,obj=None):
        payload=json.dumps(obj).encode()
        self.send_response(status)
        self.send_header('Content-Type','application/json')
        self.send_header('Content-Length',str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)
    def do_GET(self):
        host=self.headers.get('Host','').split(':')[0]
        token = parse_qs(urlsplit(self.path).query).get("probe", [""])[0]
        payload = ("<html><body>DataForge-QA:" + escape(host) + "/" + escape(token) + "</body></html>").encode()
        self.send_response(200);self.send_header('Content-Type','text/html; charset=utf-8')
        self.send_header('Content-Length',str(len(payload)));self.end_headers();self.wfile.write(payload)
    def do_POST(self):
        global credential
        length=int(self.headers.get('Content-Length',0))
        if not 0<length<1048576: return self.reply(400)
        with gate:
            body=json.loads(self.rfile.read(length))
            if self.path=='/api/classroom/device/pair':
                if body.get('code')!='testcode01234567': return self.reply(403)
                if credential is not None and body['key'] != credential: return self.reply(409)
                credential=body['key']
                save("credential.json", credential)
                return self.reply(200,{'room':'QA room','seat':1})
            if credential is None or self.headers.get('Authorization')!='Bearer '+credential: return self.reply(401)
            if self.path=='/api/classroom/device/heartbeat':
                save("heartbeat.json", {"version": body.get("version"), "time": time.time()})
                return self.reply(200,{})
            if self.path!='/api/classroom/device/policy-sync': return self.reply(404)
            if (lab / "legacy.flag").exists():
                save("legacy-hit.json", {"time": time.time()})
                return self.reply(404)
            for field in ('version','inventory','report'):
                if body.get(field) is not None: last[field]=body[field]
            last["time"] = time.time()
            save('snapshot.json',last)
            desired = load("desired.json", {})
            if body.get("inventory") is not None:
                self.server.scanned_revision = desired.get("revision")
            if getattr(self.server, "scanned_revision", None) == desired.get("revision"):
                desired["scanRequested"] = False
            return self.reply(200, desired)
if not (lab / "http-only.flag").exists():
    tls=ThreadingHTTPServer(('127.0.0.1',18499),Handler)
    ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(str(lab/'test.pem'),str(lab/'key.pem'))
    tls.socket=ctx.wrap_socket(tls.socket,server_side=True)
    threading.Thread(target=tls.serve_forever,daemon=True).start()
ThreadingHTTPServer(('127.0.0.1',18500),Handler).serve_forever()
