"""Destinations, notifications, monitoring, scheduling and API security. The cloud drives talk to fake_cloud.py, not the real providers."""
import hashlib, os, shutil, sqlite3, threading
from common import *
import fake_cloud
cloud = fake_cloud.start(8790)
s = Service(8763, DBBACKUP_TEST_CLOUD="http://127.0.0.1:8790", DBBACKUP_MONITOR_SECONDS="1")
os.makedirs("/tmp/t/dsrc", exist_ok=True); open("/tmp/t/dsrc/big.bin", "wb").write(os.urandom(45_000_000)); open("/tmp/t/dsrc/small.txt", "w").write("s")
f = s.add("connections", name="files", kind="files", settings={})

def round_trip(kind, big=True, prepare=None, **settings):
    d = s.add("destinations", name=kind, kind=kind, settings=settings)
    if prepare: prepare(d)
    s.call("POST", f"/destinations/{d}/test")
    j = s.add("jobs", name=kind + " job", connectionId=f, paths=["/tmp/t/dsrc/" + ("big.bin" if big else "small.txt")], destinations=[{"destinationId": d, "keepFulls": 2}])
    for _ in range(3): s.backup(j)
    left = s.call("GET", f"/backups?jobId={j}"); assert len(left) == 2, "retention kept " + str(len(left))
    out = "/tmp/t/dout_" + kind; shutil.rmtree(out, ignore_errors=True); s.restore(left[0]["id"], targetPath=out); name = "big.bin" if big else "small.txt"
    assert open(f"{out}/{name}", "rb").read() == open("/tmp/t/dsrc/" + name, "rb").read()
    return d, left
def folder(): shutil.rmtree("/tmp/t/dfolder", ignore_errors=True); d, left = round_trip("folder", path="/tmp/t/dfolder"); assert sorted(os.listdir("/tmp/t/dfolder")) == sorted(b["fileName"] for b in left)
def ftps():
    base = dict(host="localhost", port="2121", user="ftpt", password="ftpPass1", folder="ftp backups/x")
    d = s.add("destinations", name="untrusted", kind="ftp", settings=base); refused(lambda: s.call("POST", f"/destinations/{d}/test"), "fingerprint")
    fp = sh("openssl", "x509", "-in", "/tmp/ftp.crt", "-noout", "-fingerprint", "-sha256").split("=")[1]; round_trip("ftp", fingerprint=fp, **base)
    d = s.add("destinations", name="plain", kind="ftp", settings={**base, "security": "none"}); refused(lambda: s.call("POST", f"/destinations/{d}/test"), "")
def sftp():
    base = dict(host="localhost", port="2222", user="ftpt", folder="sftp backups/y"); d, _ = round_trip("sftp", password="ftpPass1", **base)
    pinned = [x for x in s.call("GET", "/destinations") if x["id"] == d][0]["settings"]["fingerprint"]; assert pinned.startswith("SHA256:")
    k = s.add("destinations", name="key", kind="sftp", settings={**base, "privateKey": open("/tmp/sftpkey").read()}); s.call("POST", f"/destinations/{k}/test")
    w = s.add("destinations", name="mitm", kind="sftp", settings={**base, "password": "ftpPass1", "fingerprint": "SHA256:AAAA"}); refused(lambda: s.call("POST", f"/destinations/{w}/test"), "host key has changed")
def s3(): round_trip("s3compatible", endpoint="http://127.0.0.1:5555", bucket="bkt", accessKey="a", secretKey="b", folder="x/y")
def azure():
    cs = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;"
    import base64, hmac, email.utils
    date = email.utils.formatdate(usegmt=True); name = "con1"; k = base64.b64decode(cs.split("AccountKey=")[1].split(";")[0])
    sts = f"PUT\n\n\n\n\n\n\n\n\n\n\n\nx-ms-date:{date}\nx-ms-version:2021-08-06\n/devstoreaccount1/devstoreaccount1/{name}\nrestype:container"
    sig = base64.b64encode(hmac.new(k, sts.encode(), hashlib.sha256).digest()).decode()
    r = urllib.request.Request(f"http://127.0.0.1:10000/devstoreaccount1/{name}?restype=container", method="PUT", headers={"x-ms-date": date, "x-ms-version": "2021-08-06", "Authorization": f"SharedKey devstoreaccount1:{sig}"})
    try: urllib.request.build_opener(urllib.request.ProxyHandler({})).open(r)
    except urllib.error.HTTPError as e: assert e.code == 409, e.read()
    round_trip("azure", connectionString=cs, container=name, folder="z")
def cloud_drives():
    def sign_in(d):
        u = s.call("POST", f"/destinations/{d}/connect")["url"]; q = urllib.parse.parse_qs(urllib.parse.urlparse(u).query)
        page = urllib.request.build_opener(urllib.request.ProxyHandler({})).open(q["redirect_uri"][0] + "?code=good&state=" + q["state"][0]).read().decode(); assert "is connected" in page, page
    for kind in ("onedrive", "googledrive", "dropbox", "box", "yandex"):
        for big in (True, False):
            round_trip(kind, big, sign_in, clientId="id", clientSecret="sec", folder="Bäck ups/it's")
    assert cloud.refreshes > 0, "the access token was never renewed"; assert not cloud.problems, cloud.problems
def notifications():
    cloud.hooks.clear(); ids = [s.add("notifiers", name=k, kind=k, settings={"url": f"http://127.0.0.1:8790/hook/{k}", **({"secret": "sss"} if k == "webhook" else {})}, onSuccess=True, onFailure=True, onDowntime=False) for k in ("slack", "teams", "discord", "webhook")]
    ids.append(s.add("notifiers", name="mail", kind="email", settings=dict(host="127.0.0.1", port="8791", security="none", **{"from": "a@example.com", "to": "b@example.com, c@example.com"}), onSuccess=False, onFailure=True, onDowntime=True))
    d = s.add("destinations", name="n", kind="folder", settings={"path": "/tmp/t/n"}); j = s.add("jobs", name="note <b>", connectionId=f, paths=["/tmp/t/dsrc/small.txt"], destinations=[{"destinationId": d}], notifierIds=ids); s.backup(j); time.sleep(1)
    assert set(cloud.hooks) == {"slack", "teams", "discord", "webhook"} and not cloud.mail; body, headers = cloud.hooks["webhook"]
    import hmac; assert headers["X-Signature-256"] == "sha256=" + hmac.new(b"sss", body, hashlib.sha256).hexdigest() and json.loads(body)["event"] == "success"; assert "&lt;b&gt;" in json.loads(cloud.hooks["slack"][0])["text"]
    s.call("PUT", f"/jobs/{j}", dict(name="note", connectionId=f, paths=["/nope"], destinations=[{"destinationId": d}], notifierIds=ids)); s.backup(j, expect="failed"); time.sleep(1); assert "Backup failed: note" in cloud.mail[0] and "c@example.com" in cloud.mail[0], cloud.mail
def downtime():
    import socket; cloud.mail.clear(); L = socket.create_server(("127.0.0.1", 0)); port = L.getsockname()[1]; L.close()
    c = s.add("connections", name="gone", kind="postgresql", settings=dict(host="127.0.0.1", port="5432", user="postgres", password="pg"), monitor=True); time.sleep(3); assert not cloud.mail
    s.call("PUT", f"/connections/{c}", dict(name="gone", kind="postgresql", settings=dict(host="127.0.0.1", port=str(port), user="postgres", password="pg"), monitor=True)); time.sleep(5); assert len(cloud.mail) == 1 and "server is down: gone" in cloud.mail[0], cloud.mail
    s.call("PUT", f"/connections/{c}", dict(name="gone", kind="postgresql", settings=dict(host="127.0.0.1", port="5432", user="postgres", password="pg"), monitor=True)); time.sleep(3); assert len(cloud.mail) == 2 and "server is back" in cloud.mail[1], cloud.mail
def watchdog_and_missed_schedule():
    d = s.add("destinations", name="w", kind="folder", settings={"path": "/tmp/t/w"}); mk = lambda n, miss: s.add("jobs", name=n, connectionId=f, paths=["/tmp/t/dsrc/small.txt"], destinations=[{"destinationId": d}], schedules=[dict(cron="* * * * *", type="full")], runMissed=miss)
    a, b = mk("missed", True), mk("not missed", False); s.stop(kill=True); cloud.mail.clear(); wd = lambda: subprocess.run(["dotnet", ROOT + "/src/DbBackupService/bin/Debug/net10.0/DbBackupService.dll", "watchdog"], env=s.env, capture_output=True).returncode
    assert wd() == 1 and wd() == 1; assert len(cloud.mail) == 1 and "not running" in cloud.mail[0], cloud.mail
    db = sqlite3.connect(s.data + "/service.db"); db.execute("UPDATE state SET value='2026-12-22T01:00:00.0000000Z' WHERE key='schedule:last'"); db.execute("DELETE FROM runs WHERE job IN (?,?)", (a, b))
    db.execute("INSERT INTO runs VALUES('stuck',?,'2026-12-22T01:00:00.000Z','Running',?)", (a, json.dumps(dict(id="stuck", jobId=a, jobName="missed", status="running", startedUtc="2026-12-22T01:00:00Z")))); db.commit(); db.close(); s.start(); time.sleep(4)
    assert wd() == 0 and "running again" in cloud.mail[1], cloud.mail
    pw = s.data; r = sqlite3.connect(s.data + "/service.db").execute("SELECT job, status, data FROM runs WHERE job IN (?,?)", (a, b)).fetchall()
    assert any(x[0] == a and '"missed schedule"' in x[2] for x in r) and not any("missed schedule" in x[2] for x in r if x[0] == b), r; assert any("stopped while this was running" in x[2] for x in r), r
def security():
    s2 = Service(8764)
    refused(lambda: s2.call("POST", "/settings/web", {"enabled": True, "password": "another-password"}), "desktop app"); assert s2.local("GET", "/overview")["jobs"] == []; assert oct(os.stat(s2.data).st_mode)[-3:] == "700"
    raw = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    def status(path, method="GET", **h):
        try: return raw.open(urllib.request.Request(s2.url + path, method=method, headers=h, data=b"{}" if method != "GET" else None)).status
        except urllib.error.HTTPError as e: return e.code
    for p in ("/api/v1/jobs", "/api/v1/settings", "/API/v1/jobs", "/api/v1/backups"): assert status(p) == 401, p
    key = s2.call("POST", "/settings/apikey")["key"]; assert status("/api/v1/jobs", Authorization="Bearer " + key) == 200 and status("/api/v1/jobs", Authorization="Bearer x") == 401
    r = urllib.request.Request(s2.url + "/api/v1/settings/apikey", method="POST", data=b"")
    try: s2.open(r); raise AssertionError("a cookie alone was enough to change settings")
    except urllib.error.HTTPError as e: assert e.code == 401
    c = s2.add("connections", name="x", kind="mysql", settings=dict(host="h1", user="u", password="topsecret")); got = s2.call("GET", "/connections"); assert "topsecret" not in json.dumps(got) and b"topsecret" not in open(s2.data + "/service.db", "rb").read()
    refused(lambda: s2.call("PUT", f"/connections/{c}", {**got[0], "settings": {**got[0]["settings"], "host": "evil"}}), "enter")
    for _ in range(10): refused(lambda: s2.call("POST", "/login", {"password": "bad"}), "wrong password")
    refused(lambda: s2.call("POST", "/login", {"password": "bad"}), "too many"); s2.local("POST", "/settings/web", {"enabled": False}); assert s2.local("GET", "/jobs") == []
    refused(lambda: s2.call("GET", "/jobs"), "sign in"); refused(lambda: s2.call("POST", "/login", {"password": "test-password"}), "web access is off"); assert status("/api/v1/jobs", Authorization="Bearer " + key) == 200; s2.stop()
def email_codes():
    s3 = Service(8767, codes=False); web = {"enabled": True, "password": "test-password"}; os.makedirs("/tmp/t/ec", exist_ok=True); open("/tmp/t/ec/a.txt", "w").write("one")
    refused(lambda: s3.local("POST", "/settings/web", web), "email codes"); s3.set_up_codes(); s3.local("POST", "/settings/web", web)
    ticket = s3.call("POST", "/login", {"password": "test-password"})["ticket"]; refused(lambda: s3.call("GET", "/jobs"), "sign in")
    refused(lambda: s3.call("POST", "/login/code", {"ticket": ticket, "code": "000000" if s3.code() != "000000" else "000001"}), "wrong"); s3.call("POST", "/login/code", {"ticket": ticket, "code": s3.code()})
    refused(lambda: s3.call("POST", "/login/code", {"ticket": ticket, "code": s3.code()}), "start again")
    refused(lambda: s3.call("POST", "/codes/change", {}), "desktop app"); assert s3.call("GET", "/codes")["mail"] is None and "o***@example.com" == s3.call("GET", "/codes")["sentTo"]
    c = s3.add("connections", name="f", kind="files", settings={}); d = s3.add("destinations", name="d", kind="folder", settings={"path": "/tmp/t/ecout"}); j = s3.add("jobs", name="j", connectionId=c, paths=["/tmp/t/ec/a.txt"], destinations=[{"destinationId": d}]); s3.backup(j); b = s3.latest(j)["id"]
    to = {"targetPath": "/tmp/t/ecback", "overwrite": True}; go = lambda body: s3.call("POST", f"/backups/{b}/restore", body); ask = lambda body: s3.call("POST", f"/backups/{b}/restore/code", body)
    refused(lambda: go(to), "enter the code"); refused(lambda: s3.local("POST", f"/backups/{b}/restore", to), "enter the code"); ask(to); code = s3.code(); assert "/tmp/t/ecback" in s3.mails[-1].replace("=\r\n", "") and "REPLACING" in s3.mails[-1].replace("=\r\n", "")
    refused(lambda: go({**to, "targetPath": "/etc", "code": code}), "enter the code"); r = s3.wait(go({**to, "code": code})["runId"]); assert "Approved with an emailed code" in r["log"]; refused(lambda: go({**to, "code": code}), "enter the code")
    ask(to); code = s3.code(); bad = f"{(int(code) + 1) % 1000000:06}"
    for i in range(5): refused(lambda: go({**to, "code": bad}), "too many" if i == 4 else "wrong")
    refused(lambda: go({**to, "code": code}), "enter the code")
    r = s3.wait(go({**to, "code": s3.recovery[0].lower()})["runId"]); assert "recovery code" in r["log"]; refused(lambda: go({**to, "code": s3.recovery[0]}), "enter the code"); assert s3.call("GET", "/codes")["recoveryLeft"] == 7
    other = {"mail": {"kind": "email", "name": "x", "settings": {"host": "127.0.0.1", "port": "8967", "security": "none", "from": "a@example.com", "to": "thief@example.com"}}}
    refused(lambda: s3.local("POST", "/codes/setup", other), "enter the code"); refused(lambda: s3.local("POST", "/codes/confirm", {"value": "123456"}), "send a code"); s3.local("POST", "/codes/change", {}); assert "owner@" in s3.mails[-1]
    s3.local("POST", "/codes/setup", {**other, "currentCode": s3.code()}); assert "thief@" in s3.mails[-1]; s3.local("POST", "/codes/confirm", {"value": s3.code()}); assert s3.call("GET", "/codes")["sentTo"].startswith("t***")
    for _ in range(32):
        try: ask(to)
        except ApiError as e: assert "Too many codes" in str(e); break
    else: raise AssertionError("no limit on sent codes")
    s3.stop()
def schedule_and_signed_updates():
    d = s.add("destinations", name="sch", kind="folder", settings={"path": "/tmp/t/sch"}); j = s.add("jobs", name="every minute", connectionId=f, paths=["/tmp/t/dsrc/small.txt"], destinations=[{"destinationId": d}], schedules=[dict(cron="* * * * *", type="full")])
    os.makedirs("/tmp/t/upd", exist_ok=True); os.chdir("/tmp/t/upd"); open("app.zip", "wb").write(b"zip")
    sh("openssl", "ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", "k.pem"); pub = sh("openssl", "ec", "-in", "k.pem", "-pubout")
    good = json.loads(sh(ROOT + "/deploy/make-update.sh", "9.9.9", "app.zip", "http://x/app.zip", "k.pem"))
    import http.server; body = {}
    class H(http.server.BaseHTTPRequestHandler):
        def do_GET(self): b = json.dumps(body).encode(); self.send_response(200); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(b))); self.end_headers(); self.wfile.write(b)
        def log_message(self, *a): pass
    srv = http.server.HTTPServer(("127.0.0.1", 8795), H); threading.Thread(target=srv.serve_forever, daemon=True).start()
    cfg = {**s.call("GET", "/settings")["settings"], "updateManifestUrl": "http://127.0.0.1:8795/u", "updatePublicKeyPem": pub}; s.call("PUT", "/settings", cfg)
    body.update(good); assert s.call("POST", "/updates/check")["available"] == "9.9.9"
    body["url"] = "http://evil/app.zip"; refused(lambda: s.call("POST", "/updates/check"), "wrong signature")
    for _ in range(70):
        r = s.call("GET", f"/runs?jobId={j}")
        if r and r[0]["status"] == "success": break
        time.sleep(1)
    assert r and r[0]["trigger"] == "schedule" and r[0]["status"] == "success", r
    at = r[0]["startedUtc"]; n = lambda q: len(s.call("GET", f"/runs?jobId={j}&{q}")); assert n("from=2020-01-01T00:00:00Z") >= 1 and n("to=2020-01-01T00:00:00Z") == 0 and n("from=2090-01-01T00:00:00Z") == 0
    assert all(x["startedUtc"] < at for x in s.call("GET", "/runs?to=" + at))
if __name__ == "__main__":
    A = [schedule_and_signed_updates, folder, ftps, sftp, s3, azure, cloud_drives, notifications, downtime, watchdog_and_missed_schedule, security, email_codes]
    main([t for t in A if len(sys.argv) < 2 or t.__name__ in sys.argv[1:]])
