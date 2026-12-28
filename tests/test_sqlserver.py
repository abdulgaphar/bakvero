import os
from common import *
s = Service(8761)
C = dict(name="sql", kind="sqlserver", settings=dict(server="localhost,11433", user="sa", password=SA, trustCertificate="true", serverBackupDir="/backup", accessPath="/tmp/t/sqlbak"))
conn = s.add("connections", **C)
dest = s.add("destinations", name="local", kind="folder", settings={"path": "/tmp/t/out_sql"})
D = "Sales ]x"; QD = "[Sales ]]x]"
def fresh(name, q=None):
    tsql(f"IF DB_ID('{name}') IS NOT NULL BEGIN DROP DATABASE {q or '['+name+']'} END; CREATE DATABASE {q or '['+name+']'}; ALTER DATABASE {q or '['+name+']'} SET RECOVERY FULL")
def job(name, dbs, **k): return s.add("jobs", **{**dict(name=name, connectionId=conn, databases=dbs, destinations=[{"destinationId": dest}]), **k})
def rows(db): return tsql("SELECT STRING_AGG(CAST(id AS varchar), ',') WITHIN GROUP (ORDER BY id) FROM t", db)
def ins(db, n): tsql(f"INSERT t VALUES({n})", db)

def connection_and_list():
    s.call("POST", f"/connections/{conn}/test"); fresh(D, QD)
    assert D in s.call("GET", f"/connections/{conn}/databases")["databases"]
    bad = s.add("connections", **{**C, "settings": {**C["settings"], "password": "wrong"}})
    refused(lambda: s.call("POST", f"/connections/{bad}/test"), "login failed")
def chain():
    global J
    tsql("CREATE TABLE t(id int)", D); J = job("chain", [D], encryptionPassword="sécret")
    r = s.backup(J, "log"); assert "takes a full backup" in r["log"] and s.latest(J)["type"] == "full"
    ins(D, 1); s.backup(J, "log"); ins(D, 2); s.backup(J, "differential"); ins(D, 3); s.backup(J, "log"); ins(D, 4)
    tsql("WAITFOR DELAY '00:00:02'"); stop = tsql("SELECT CONVERT(varchar(23), GETDATE(), 126)"); tsql("WAITFOR DELAY '00:00:02'"); ins(D, 5); s.backup(J, "log")
    all_ = s.call("GET", f"/backups?jobId={J}")
    assert [b["type"] for b in all_][::-1] == ["full", "log", "differential", "log", "log"], all_
    plan = s.call("GET", f"/backups/{all_[0]['id']}/plan"); assert [p["type"] for p in plan] == ["full", "differential", "log", "log"]
    for i, want in enumerate(["1,2,3,4,5", "1,2,3", "1,2", "1"]):
        s.restore(all_[i]["id"], targetDatabase=f"copy{i}", overwrite=True); assert rows(f"copy{i}") == want, (i, rows(f"copy{i}"))
    s.restore(all_[0]["id"], targetDatabase="copystop", overwrite=True, stopAt=stop); assert rows("copystop") == "1,2,3,4", rows("copystop")
    assert not [f for f in os.listdir("/tmp/t/sqlbak") if f.startswith("dbbackup_") and "undo" not in f], os.listdir("/tmp/t/sqlbak")
def one_click_over_original():
    b = s.latest(J)["id"]; refused(lambda: s.restore(b), "already exists")
    ins(D, 99); s.restore(b, overwrite=True); assert rows(D) == "1,2,3,4,5"
    assert tsql(f"SELECT user_access_desc FROM sys.databases WHERE name='{D}'") == "MULTI_USER"
    r = s.backup(J, "log"); assert s.latest(J)["type"] == "full", r["log"]
def broken_chains():
    fresh("brk"); tsql("CREATE TABLE t(id int)", "brk"); j = job("brk", ["brk"]); s.backup(j)
    ins("brk", 1); tsql("BACKUP LOG brk TO DISK='/backup/alien.trn' WITH INIT"); ins("brk", 2)
    r = s.backup(j, "log"); assert "gap" in r["log"] and s.latest(j)["type"] == "full", r["log"]
    tsql("BACKUP DATABASE brk TO DISK='/backup/alien.bak' WITH INIT"); r = s.backup(j, "differential")
    assert "another tool" in r["log"].lower() and s.latest(j)["type"] == "full", r["log"]
    s.restore(s.latest(j)["id"], targetDatabase="brk2", overwrite=True); assert rows("brk2") == "1,2"
def simple_model_and_missing_db():
    fresh("simp"); tsql("ALTER DATABASE simp SET RECOVERY SIMPLE"); j = job("simp", ["simp"]); s.backup(j)
    assert "SIMPLE" in s.backup(j, "log", "failed")["error"]
    j = job("part", ["simp", "nope"]); assert "nope" in s.backup(j, expect="partial")["error"]
def log_shipping():
    fresh("ship"); tsql("CREATE TABLE t(id int)", "ship"); tsql("IF DB_ID('ship_dr') IS NOT NULL DROP DATABASE ship_dr")
    refused(lambda: job("ship0", ["ship"], logShipping=dict(connectionId=conn, suffix="", standby=True)), "suffix")
    j = job("ship", ["ship"], logShipping=dict(connectionId=conn, suffix="_dr", standby=True))
    s.backup(j)
    for i in range(1, 4): ins("ship", i); s.backup(j, "log"); assert rows("ship_dr") == ",".join(map(str, range(1, i + 1)))
    s.backup(j); ins("ship", 4); r = s.backup(j, "log"); assert rows("ship_dr") == "1,2,3,4" and "rebuilt" not in r["log"], r["log"]
    fresh("other_dr"); fresh("other"); tsql("CREATE TABLE t(id int)", "other")
    j = job("ship2", ["other"], logShipping=dict(connectionId=conn, suffix="_dr", standby=False)); assert "will not overwrite" in s.backup(j, expect="partial")["error"]
def bacpac():
    c = s.add("connections", **{**C, "name": "azure-like", "settings": {**C["settings"], "method": "bacpac"}}); fresh("bp"); tsql("CREATE TABLE t(id int primary key); INSERT t VALUES(7)", "bp")
    j = s.add("jobs", name="bp", connectionId=c, databases=["bp"], destinations=[{"destinationId": dest}]); s.backup(j); tsql("INSERT t VALUES(8)", "bp")
    s.restore(s.latest(j)["id"], overwrite=True); assert rows("bp") == "7"
def star_job():
    r = s.backup(job("all", ["*"])); done = {b["database"] for b in s.call("GET", "/backups?limit=500") if b["jobName"] == "all"}
    assert {"brk", "simp", D} <= done and "master" not in done, (done, r["error"])
if __name__ == "__main__": import sys; T = [connection_and_list, chain, one_click_over_original, broken_chains, simple_model_and_missing_db, log_shipping, bacpac, star_job]; main([t for t in T if len(sys.argv) < 2 or t.__name__ in sys.argv[1:]])
