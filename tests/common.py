"""Shared helpers: starts the service against local servers and calls its API."""
import atexit, traceback, json, os, re, shutil, subprocess, sys, time, urllib.request, urllib.error
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SA = "Str0ng!Passw0rd"

class Service:
    def __init__(self, port, codes=True, **env):
        self.port, self.mails = port, start_mail(port)
        self.data, self.url = f"/tmp/t/data{port}", f"http://localhost:{port}"
        shutil.rmtree(self.data, ignore_errors=True)
        self.env = {**os.environ, "TEST_MAIL": f"/tmp/t/mail{port}.txt", "TEST_MAIL_PORT": str(port + 200), "DBBACKUP_DATA": self.data, "DBBACKUP_URL": self.url, **env}
        self.start()
        self.key = None
        import http.cookiejar
        jar = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
        self.open = jar.open
        if codes: self.set_up_codes(); self.local("POST", "/settings/web", {"enabled": True, "password": "test-password"}); self.sign_in()
    def set_up_codes(self):
        self.local("POST", "/codes/setup", {"mail": {"kind": "email", "name": "x", "settings": {"host": "127.0.0.1", "port": str(self.port + 200), "security": "none", "from": "app@example.com", "to": "owner@example.com"}}})
        self.recovery = self.local("POST", "/codes/confirm", {"value": self.code()})["recovery"]
    def code(self): return re.search(r"Subject: Bakvero code: (\d{6})", self.mails[-1])[1]
    def sign_in(self):
        ticket = self.call("POST", "/login", {"password": "test-password"})["ticket"]
        self.call("POST", "/login/code", {"ticket": ticket, "code": self.code()})
    def start(self):
        self.log = open(f"{self.data}.log", "ab")
        self.proc = subprocess.Popen(["dotnet", ROOT + "/src/DbBackupService/bin/Debug/net10.0/DbBackupService.dll"], env=self.env, stdout=self.log, stderr=self.log)
        atexit.register(self.proc.kill)  # Otherwise the next run finds the port in use.
        for _ in range(100):
            try: urllib.request.build_opener(urllib.request.ProxyHandler({})).open(self.url + "/healthz"); return
            except OSError: time.sleep(.2)
        raise SystemExit("The service did not start: " + open(f"{self.data}.log").read()[-3000:])
    def local(self, method, path, body=None):
        """Calls the API over the local channel, as the desktop app does."""
        import http.client, socket
        c = http.client.HTTPConnection("localhost"); c.sock = socket.socket(socket.AF_UNIX); c.sock.connect(self.data + "/service.sock")
        c.request(method, "/api/v1" + path, json.dumps(body) if body is not None else None, {"Content-Type": "application/json"}); r = c.getresponse(); text = r.read().decode()
        if r.status >= 400: raise ApiError(r.status, text)
        return json.loads(text)
    def stop(self, kill=False):
        (self.proc.kill if kill else self.proc.terminate)(); self.proc.wait()
    def call(self, method, path, body=None):
        r = urllib.request.Request(self.url + "/api/v1" + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                   headers={"Content-Type": "application/json", "X-Requested-With": "console"})
        try: return json.load(self.open(r))
        except urllib.error.HTTPError as e: raise ApiError(e.code, e.read().decode()) from None
    def add(self, path, **body): return self.call("POST", "/" + path, body)["id"]
    def wait(self, run_id, expect="success"):
        for _ in range(900):
            r = self.call("GET", "/runs/" + run_id)
            if r["status"] != "running": break
            time.sleep(.1)
        assert r["status"] == expect, f"expected {expect}, got {r['status']}: {r['error']}\n{r['log']}"
        return r
    def backup(self, job, type="full", expect="success"): return self.wait(self.call("POST", f"/jobs/{job}/run", {"type": type})["runId"], expect)
    def latest(self, job, db=None): return self.call("GET", f"/backups?jobId={job}" + (f"&database={urllib.parse.quote(db)}" if db else ""))[0]
    def start_restore(self, backup, **body):
        self.call("POST", f"/backups/{backup}/restore/code", body)
        return self.call("POST", f"/backups/{backup}/restore", {**body, "code": self.code()})
    def restore(self, backup, expect="success", **body): return self.wait(self.start_restore(backup, **body)["runId"], expect)

def start_mail(port):
    """Receives mail on port + 200. Also keeps the newest message in a file, for the desktop tests."""
    import socketserver, threading; mails = []
    class Mail(socketserver.StreamRequestHandler):
        def handle(self):
            w = lambda s: self.wfile.write(s.encode() + b"\r\n"); w("220 test")
            while line := self.rfile.readline():
                c = line[:4].upper()
                if c == b"DATA":
                    w("354 go"); t = b""
                    while (l := self.rfile.readline()) != b".\r\n": t += l
                    mails.append(t.decode()); open(f"/tmp/t/mail{port}.txt", "w").write(t.decode()); w("250 ok")
                elif c == b"QUIT": w("221 bye"); return
                else: w("250 ok")
    class Server(socketserver.ThreadingTCPServer): allow_reuse_address = daemon_threads = True
    threading.Thread(target=Server(("127.0.0.1", port + 200), Mail).serve_forever, daemon=True).start()
    return mails

class ApiError(Exception):
    def __init__(s, code, text): super().__init__(f"{code}: {text}"); s.code = code

def sh(*a, input=None, env=None):
    r = subprocess.run(a, input=input, capture_output=True, text=True, env={**os.environ, **(env or {})})
    assert r.returncode == 0, f"{a}: {r.stderr}{r.stdout}"
    return r.stdout.strip()
def tsql(q, db="master"):
    return sh("docker", "exec", "mssql", "/opt/mssql-tools18/bin/sqlcmd", "-C", "-S", "localhost", "-U", "sa", "-P", SA, "-d", db, "-h", "-1", "-W", "-b", "-Q", "SET NOCOUNT ON; SET QUOTED_IDENTIFIER ON; " + q)
def my(q, db=None): return sh("mysql", "-N", *(["-D", db] if db else []), "-e", q)
def pg(q, db="postgres", port=5432):
    return sh("psql", "-h", "127.0.0.1", "-p", str(port), "-U", "postgres", "-d", db, "-Atc", q, env={"PGPASSWORD": "pg"})

def refused(f, text):
    try: f()
    except (ApiError, AssertionError) as e:
        assert text.lower() in str(e).lower(), f"wrong error: {e}"; return
    raise AssertionError("expected an error containing: " + text)

def main(tests):
    failed = 0
    for t in tests:
        t0 = time.time()
        try: t(); print(f"PASS {t.__name__} ({time.time()-t0:.1f}s)", flush=True)
        except BaseException as e: failed += 1; print(f"FAIL {t.__name__}: line {traceback.extract_tb(e.__traceback__)[-1].lineno} {type(e).__name__} {e}", flush=True)
    sys.exit(failed > 0)
import urllib.parse
