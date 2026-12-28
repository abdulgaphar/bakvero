"""Local stand-ins for the cloud drive APIs, plus webhook and mail receivers. Written from the providers' public documentation."""
import base64, hashlib, json, re, socketserver, threading, urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
class State: pass
def start(port):
    S = State(); S.files, S.sessions, S.hooks, S.mail, S.problems = {}, {}, {}, [], []; S.refreshes = 0; S.valid = {}; S.refresh = {}; S.n = 0; S.nodes = {"root": None, "0": None}; lock = threading.RLock()
    def new(): S.n += 1; return f"id{S.n}"
    class H(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"
        def log_message(self, *a): pass
        def out(self, code, body=b"", **h):
            if not isinstance(body, bytes): body = json.dumps(body).encode()
            self.send_response(code); [self.send_header(k.replace("_", "-"), v) for k, v in h.items()]
            if code != 204: self.send_header("Content-Length", str(len(body)))
            self.end_headers(); self.wfile.write(body)
        def handle_any(self):
            if self.headers.get("Transfer-Encoding") == "chunked":
                b = b""
                while (n := int(self.rfile.readline(), 16)): b += self.rfile.read(n); self.rfile.readline()
                self.rfile.readline()
            else: b = self.rfile.read(int(self.headers.get("Content-Length") or 0))
            u = urllib.parse.urlparse(self.path); q = {k: v[0] for k, v in urllib.parse.parse_qs(u.query).items()}; _, host, *rest = u.path.split("/"); path = urllib.parse.unquote("/".join(rest)); me = f"http://127.0.0.1:{port}"
            with lock:
                try: self.route(host, path, q, b, me)
                except Exception as e: S.problems.append(f"{self.command} {self.path}: {type(e).__name__} {e}"); self.out(400, {"error": str(e)})
        def rng(self, b, size, have):
            m = re.fullmatch(r"bytes (\d+)-(\d+)/(\d+)", self.headers["Content-Range"]); a, z, t = map(int, m.groups()); assert a == have and z - a + 1 == len(b) and t == (size or t), f"bad range {m[0]} have {have} len {len(b)}"; return z + 1 == t
        def auth(self, scheme="Bearer"):
            t = self.headers.get("Authorization", "").split(" "); 
            if len(t) == 2 and t[0] == scheme and S.valid.get(t[1], 0) > 0: S.valid[t[1]] -= 1; return True
            self.out(401, {"error": "expired"}); return False
        def route(self, host, path, q, b, me):
            js = lambda: json.loads(b)
            if host == "hook": S.hooks[path] = (b, dict(self.headers)); return self.out(200, b"ok")
            if path.endswith("token"):
                f = dict(urllib.parse.parse_qsl(b.decode())); assert f["client_id"] == "id" and f["client_secret"] == "sec"
                if f["grant_type"] == "refresh_token":
                    if not S.refresh.pop(f["refresh_token"], None): return self.out(400, {"error": "invalid_grant"})  # Single use, as with Box.
                    S.refreshes += 1
                else: assert f["code"] == "good" and f["redirect_uri"].endswith("/oauth/callback")
                a, r = new(), new(); S.valid[a] = 9; S.refresh[r] = 1; return self.out(200, dict(access_token=a, refresh_token=r, expires_in=3600))
            if host == "upload-url":  # Pre-signed addresses: these must not carry the token.
                assert "Authorization" not in self.headers, "token sent to upload address"; x = S.sessions[path]
                if x["kind"] == "yandex": S.files[x["name"]] = b; return self.out(201)
                if x["kind"] == "yget": return self.out(200, S.files[x["name"]])
                if x["kind"] == "graph": assert len(b) % 327680 == 0 or self.headers["Content-Range"].split("/")[0].endswith("-" + str(int(self.headers["Content-Range"].split("/")[1]) - 1))
                last = self.rng(b, None, len(x["data"])); x["data"] += b
                if last: S.files[x["name"]] = bytes(x["data"]); return self.out(201, {"id": x["name"]})
                return self.out(202, {}) if x["kind"] == "graph" else self.out(308, Range=f"bytes=0-{len(x['data']) - 1}")
            if not self.auth("OAuth" if "yandex" in host else "Bearer"): return
            def session(kind, name): i = new(); S.sessions[i] = dict(kind=kind, name=name, data=bytearray()); return i
            if host == "graph.microsoft.com":
                m = re.fullmatch(r"v1.0/me/drive/root:/(.+?)(:/createUploadSession|:/content)?", path); name = "g:" + m[1]
                if m[2] == ":/createUploadSession": assert js()["item"]["@microsoft.graph.conflictBehavior"] == "replace"; return self.out(200, {"uploadUrl": f"{me}/graph-up/{session('graph', name)}".replace("graph-up", "upload-url")})
                if m[2]: return self.out(200, S.files[name])
                return self.out(204 if S.files.pop(name, None) is not None else 404)
            if host == "www.googleapis.com":
                if path == "upload/drive/v3/files": j = js(); assert j["parents"][0] in S.nodes; i = new(); S.nodes[i] = (j["parents"][0], j["name"], False); return self.out(200, b"", Location=f"{me}/upload-url/{session('goog', i)}")
                if path == "drive/v3/files" and self.command == "POST": j = js(); i = new(); S.nodes[i] = (j["parents"][0], j["name"], True); return self.out(200, {"id": i})
                if path == "drive/v3/files":
                    m = re.fullmatch(r"name='(.*)' and '(\w+)' in parents and trashed=false and mimeType(=|!=)'application/vnd.google-apps.folder'", q["q"]); k = (m[2], m[1].replace("\\'", "'"), m[3] == "="); return self.out(200, {"files": [{"id": i} for i, n in S.nodes.items() if n == k]})
                i = path.split("/")[-1]
                if self.command == "DELETE": del S.nodes[i]; S.files.pop(i, 0); return self.out(204)
                assert q["alt"] == "media"; return self.out(200, S.files[i])
            if "dropboxapi" in host:
                if path == "2/files/delete_v2": return self.out(200, {}) if S.files.pop("d:" + js()["path"], None) is not None else self.out(409, {"error_summary": "path_lookup/not_found/"})
                self.headers["Dropbox-API-Arg"].encode("ascii"); a = json.loads(self.headers["Dropbox-API-Arg"])
                if path.endswith("download"): return self.out(200, S.files["d:" + a["path"]])
                assert self.headers["Content-Type"] == "application/octet-stream"
                if path.endswith("start"): i = session("dbx", ""); S.sessions[i]["data"] += b; return self.out(200, {"session_id": i})
                x = S.sessions[a["cursor"]["session_id"]]; assert a["cursor"]["offset"] == len(x["data"]); x["data"] += b
                if path.endswith("append_v2"): return self.out(200, b"null")
                S.files["d:" + a["commit"]["path"]] = bytes(x["data"]); return self.out(200, {"size": len(x["data"])})
            if host in ("api.box.com", "upload.box.com"):
                def add(par, name, folder): i = new(); assert (par, name, folder) not in S.nodes.values(), "name in use"; S.nodes[i] = (par, name, folder); return i
                if m := re.fullmatch(r"2.0/folders/(\w+)/items", path): e = [{"id": i, "type": "folder" if n[2] else "file", "name": n[1]} for i, n in S.nodes.items() if n and n[0] == m[1]]; return self.out(200, {"entries": e, "total_count": len(e)})
                if path == "2.0/folders": j = js(); return self.out(201, {"id": add(j["parent"]["id"], j["name"], True)})
                if path == "api/2.0/files/content":
                    bd = re.search('boundary="?([^";]+)', self.headers["Content-Type"])[1].encode(); parts = b.split(b"--" + bd)[1:-1]; assert b"name=attributes" in parts[0] or b'name="attributes"' in parts[0]
                    a = json.loads(parts[0].split(b"\r\n\r\n", 1)[1]); data = parts[1].split(b"\r\n\r\n", 1)[1][:-2]; assert hashlib.sha1(data).hexdigest() == self.headers["Content-MD5"]; i = add(a["parent"]["id"], a["name"], False); S.files[i] = data; return self.out(201, {"entries": [{"id": i}]})
                if path == "api/2.0/files/upload_sessions": j = js(); assert j["file_size"] >= 20000000; i = session("box", (j["folder_id"], j["file_name"])); return self.out(201, {"id": i, "part_size": 8388608})
                if m := re.fullmatch(r"api/2.0/files/upload_sessions/(\w+)(/commit)?", path):
                    x = S.sessions[m[1]]; d = lambda v: "sha=" + base64.b64encode(hashlib.sha1(v).digest()).decode()
                    if m[2]:
                        assert self.headers["Digest"] == d(bytes(x["data"])) and len(js()["parts"]) == x["np"]
                        if not x.get("asked"): x["asked"] = 1; return self.out(202, b"", Retry_After="1")
                        i = add(*x["name"], False); S.files[i] = bytes(x["data"]); return self.out(201, {"entries": [{"id": i}]})
                    assert self.headers["Digest"] == d(b); self.rng(b, None, len(x["data"])); o = len(x["data"]); x["data"] += b; x["np"] = x.get("np", 0) + 1; return self.out(200, {"part": {"part_id": new(), "offset": o, "size": len(b)}})
                i = path.split("/")[2]
                if self.command == "DELETE": del S.nodes[i]; S.files.pop(i); return self.out(204)
                return self.out(200, S.files[i])
            if host == "cloud-api.yandex.net":
                p = "y:" + q["path"]
                if path.endswith("/upload"): assert p.rsplit("/", 1)[0] in S.files, "folder missing"; return self.out(200, {"href": f"{me}/upload-url/{session('yandex', p)}"})
                if path.endswith("/download"): return self.out(200, {"href": f"{me}/upload-url/{session('yget', p)}"})
                if self.command == "PUT": c = 409 if p in S.files else 201; S.files[p] = b""; return self.out(c, {})
                return self.out(204 if S.files.pop(p, None) is not None else 404)
            raise ValueError("unknown host " + host)
        do_GET = do_POST = do_PUT = do_DELETE = handle_any
    class M(socketserver.StreamRequestHandler):
        def handle(self):
            w = lambda t: self.wfile.write(t.encode() + b"\r\n"); w("220 test")
            while line := self.rfile.readline():
                c = line[:4].upper()
                if c == b"DATA":
                    w("354 go"); t = b""
                    while (l := self.rfile.readline()) != b".\r\n": t += l
                    S.mail.append(t.decode()); w("250 ok")
                elif c == b"QUIT": w("221 bye"); return
                else: w("250 ok")
    class MS(socketserver.ThreadingTCPServer): allow_reuse_address = True
    for srv in (ThreadingHTTPServer(("127.0.0.1", port), H), MS(("127.0.0.1", port + 1), M)): threading.Thread(target=srv.serve_forever, daemon=True).start()
    return S
