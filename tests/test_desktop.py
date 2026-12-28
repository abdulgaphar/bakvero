"""Runs the desktop screens against a service: once from an empty start, once with sample data. Pictures go to /tmp/t/shots."""
import datetime, random, sqlite3
from common import *
exe = ["dotnet", ROOT + "/tests/DesktopTests/bin/Debug/net10.0/DesktopTests.dll", "/tmp/t/shots"]
def run(s, mode):
    r = subprocess.run([*exe, mode], env=s.env, capture_output=True, text=True, timeout=110); s.stop(); assert r.returncode == 0, r.stdout[-3000:] + r.stderr[-2000:]
def first_use():
    my("DROP DATABASE IF EXISTS shop_copy; DROP DATABASE IF EXISTS shop; CREATE DATABASE shop; CREATE TABLE shop.t(id int primary key); INSERT INTO shop.t VALUES(1),(2)")
    s = Service(8771, codes=False); run(s, "empty"); assert my("SELECT COUNT(*) FROM t", "shop_copy") == "2"
def with_data():
    s = Service(8772); random.seed(4); now = datetime.datetime.now(datetime.timezone.utc)
    sql = s.add("connections", name="SQL-PROD-01", kind="sqlserver", settings=dict(server="sql-prod-01", user="backup", password="x", method="native"), monitor=True)
    dr = s.add("connections", name="SQL-STANDBY", kind="sqlserver", settings=dict(server="sql-dr", user="backup", password="x"), monitor=True)
    m = s.add("connections", name="Web shop MySQL", kind="mysql", settings=dict(host="10.0.4.12", user="backup", password="x"), monitor=True)
    p = s.add("connections", name="Analytics PostgreSQL", kind="postgresql", settings=dict(host="10.0.4.20", user="backup", password="x"), monitor=False); f = s.add("connections", name="File server", kind="files", settings={})
    nas = s.add("destinations", name="Office NAS", kind="folder", settings={"path": "\\\\nas01\\backups"}); s3 = s.add("destinations", name="Offsite S3", kind="s3", settings=dict(bucket="acme-backups", region="eu-west-1", accessKey="a", secretKey="b")); sf = s.add("destinations", name="Data centre SFTP", kind="sftp", settings=dict(host="sftp.example.com", user="u", password="p"))
    n = s.add("notifiers", name="IT team email", kind="email", settings=dict(host="smtp.example.com", **{"from": "a@example.com", "to": "it@example.com"}))
    D = lambda *a: [{"destinationId": x, "keepDays": 30} for x in a]; J = lambda *c: [dict(cron=a, type=b) for a, b in c]
    jobs = [(s.add("jobs", name="ERP databases", connectionId=sql, databases=["ERP", "Payroll"], destinations=D(nas, s3), notifierIds=[n], encryptionPassword="k", schedules=J(("0 2 * * *", "full"), ("*/15 * * * *", "log")), logShipping=dict(connectionId=dr, suffix="", standby=True)), sql, "sqlserver", ["ERP", "Payroll"], ["full", "log", "log"], [nas, s3], 4.2e9),
            (s.add("jobs", name="Web shop", connectionId=m, databases=["shop"], destinations=D(s3), notifierIds=[n], encryptionPassword="k", schedules=J(("30 1 * * *", "full"), ("0 * * * *", "incremental"))), m, "mysql", ["shop"], ["full", "incremental"], [s3], 6.1e8),
            (s.add("jobs", name="Analytics", connectionId=p, databases=["*"], destinations=D(sf), schedules=J(("0 3 * * 0", "full"))), p, "postgresql", ["events", "reports"], ["full"], [sf], 1.9e9),
            (s.add("jobs", name="Shared documents", connectionId=f, paths=["D:\\Documents"], destinations=D(nas, sf), notifierIds=[n], schedules=J(("0 22 * * *", "full"))), f, "files", ["files"], ["full"], [nas, sf], 9.0e8)]
    db = sqlite3.connect(s.data + "/service.db"); iso = lambda t: t.strftime("%Y-%m-%dT%H:%M:%S.") + f"{t.microsecond // 1000:03d}Z"; k = 0
    for ji, (j, c, eng, dbs, types, ds, size) in enumerate(jobs):
        name = ["ERP databases", "Web shop", "Analytics", "Shared documents"][ji]
        for day in range(13, -1, -1):
            if ji == 2 and day % 7 != 2: continue
            for ti, t in enumerate(types):
                k += 1; at = now - datetime.timedelta(days=day, minutes=190 - ti * 70 + ji * 7); st = "failed" if (ji, day, ti) in ((1, 5, 0),) else "partial" if (ji, day, ti) == (3, 9, 0) else "success"; rid = f"r{k:05d}"
                run_ = dict(id=rid, jobId=j, jobName=name, action="backup", trigger="schedule", type=t, status=st, startedUtc=iso(at), endedUtc=iso(at + datetime.timedelta(seconds=int(size / 3e7) + 9)), error="", log="Example run"); db.execute("INSERT INTO runs VALUES(?,?,?,?,?)", (rid, j, iso(at), st.capitalize(), json.dumps(run_)))
                if st != "failed":
                    for x in dbs:
                        chain = f"c{ji}{day}{x}"; bid = chain if ti == 0 else f"b{k}{x}"; b = dict(id=bid, runId=rid, jobId=j, jobName=name, connectionId=c, engine=eng, database=x, type=t, chainId=chain, createdUtc=iso(at), fileName=bid, size=int(size * (1 if ti == 0 else .012) * random.uniform(.9, 1.1)), sha256="", encrypted=False, meta={}); db.execute("INSERT INTO backups VALUES(?,?,?,?,?,?,NULL)", (bid, j, x, chain, iso(at), json.dumps(b))); [db.execute("INSERT INTO copies VALUES(?,?)", (bid, d)) for d in ds]
    db.commit(); db.close(); run(s, "full")
if __name__ == "__main__": T = [first_use, with_data]; main([t for t in T if len(sys.argv) < 2 or t.__name__ in sys.argv[1:]])
