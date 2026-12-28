import os
from common import *
s = Service(8762)
dest = s.add("destinations", name="local", kind="folder", settings={"path": "/tmp/t/out_my"})
m = s.add("connections", name="my", kind="mysql", settings=dict(host="127.0.0.1", user="bk", password='p"a\\ss w'))
P = dict(host="127.0.0.1", user="postgres", password="pg")
p = s.add("connections", name="pg", kind="postgresql", settings=P)
def job(name, c, dbs, **k): return s.add("jobs", **{**dict(name=name, connectionId=c, databases=dbs, destinations=[{"destinationId": dest}]), **k})
def rows(db): return my("SELECT GROUP_CONCAT(id ORDER BY id) FROM t", db)
def fresh(db): my(f"DROP DATABASE IF EXISTS `{db}`; CREATE DATABASE `{db}` CHARACTER SET latin1; CREATE TABLE `{db}`.t(id int primary key, x varchar(50) charset utf8mb4)")

def mysql_incremental():
    fresh("shop-1"); fresh("other"); my("INSERT t VALUES(1,'é😀')", "shop-1"); j = job("inc", m, ["shop-1"], encryptionPassword="pw")
    s.backup(j, "incremental"); assert s.latest(j)["type"] == "full"
    my("INSERT t VALUES(2,'b'); ALTER TABLE t ADD y int", "shop-1"); my("INSERT t VALUES(50,'no')", "other"); r = s.backup(j, "incremental"); assert s.latest(j)["type"] == "incremental", r["log"]
    my("INSERT t VALUES(3,'c',9)", "shop-1"); time.sleep(2); stop = my("SELECT DATE_FORMAT(NOW(),'%Y-%m-%dT%H:%i:%s')"); time.sleep(2); my("DELETE FROM t WHERE id=1", "shop-1"); s.backup(j, "incremental")
    b = s.call("GET", f"/backups?jobId={j}"); assert [x["type"] for x in b] == ["incremental", "incremental", "full"]
    for i, want in enumerate(["2,3", "1,2", "1"]):
        s.restore(b[i]["id"], targetDatabase=f"mc{i}", overwrite=True); assert rows(f"mc{i}") == want, (i, rows(f"mc{i}"))
    s.restore(b[0]["id"], targetDatabase="mcs", overwrite=True, stopAt=stop); assert rows("mcs") == "1,2,3" and my("SELECT x FROM t WHERE id=1", "mcs") == "é😀"
    assert rows("shop-1") == "2,3" and rows("other") == "50"
    refused(lambda: s.restore(b[0]["id"]), "already exists"); my("DROP TABLE t; CREATE TABLE junk(a int)", "shop-1"); s.restore(b[0]["id"], overwrite=True)
    assert rows("shop-1") == "2,3" and my("SHOW TABLES", "shop-1") == "t"; s.backup(j, "incremental"); assert s.latest(j)["type"] == "full"
def mysql_unsafe_statements():
    fresh("ua"); fresh("ub"); j = job("unsafe", m, ["ua"]); s.backup(j)
    my("ALTER TABLE ua.t ADD z int"); r = s.backup(j, "incremental"); assert s.latest(j)["type"] == "full" and "cannot be replayed" in r["log"], r["log"]
    my("ALTER TABLE ub.t ADD z int", "ua"); r = s.backup(j, "incremental"); assert s.latest(j)["type"] == "full", r["log"]
    my("ALTER TABLE ua.t ADD q int", "ua"); r = s.backup(j, "incremental"); assert s.latest(j)["type"] == "incremental", r["log"]
    b = s.latest(j)["id"]; assert "names ua directly" in s.restore(b, "failed", targetDatabase="uacopy")["error"]; assert my("SHOW DATABASES LIKE 'uacopy'") == ""
    s.restore(b, overwrite=True); assert "q" in my("SHOW COLUMNS FROM t", "ua")
def mysql_plain_user():
    """A user without server-wide rights, as on shared hosting, can still take full backups."""
    fresh("own"); my("DROP USER IF EXISTS 'low'@'%'; CREATE USER 'low'@'%' IDENTIFIED BY 'x'; GRANT ALL ON own.* TO 'low'@'%'")
    c = s.add("connections", name="low", kind="mysql", settings=dict(host="127.0.0.1", user="low", password="x")); s.backup(job("low", c, ["own"]))
def mysql_purged_logs():
    fresh("pu"); j = job("purge", m, ["pu"]); s.backup(j); my("FLUSH BINARY LOGS"); last = my("SHOW BINARY LOGS").split("\n")[-1].split("\t")[0]; time.sleep(1); my(f"PURGE BINARY LOGS TO '{last}'")
    r = s.backup(j, "incremental"); assert "already removed" in r["log"] and s.latest(j)["type"] == "full"
def pg_dump():
    for d in ('we"ird', 'pgcopy'): pg(f"""DROP DATABASE IF EXISTS "{d.replace('"','""')}" """)
    pg('CREATE DATABASE "we""ird"'); pg("CREATE TABLE t(id int); INSERT INTO t VALUES(1),(2)", 'we"ird'); j = job("pgd", p, ['we"ird']); s.backup(j); b = s.latest(j)["id"]
    pg("INSERT INTO t VALUES(3)", 'we"ird'); s.restore(b, targetDatabase="pgcopy"); assert pg("SELECT count(*) FROM t", "pgcopy") == "2"
    refused(lambda: s.restore(b), "already exists"); s.restore(b, overwrite=True); assert pg("SELECT count(*) FROM t", 'we"ird') == "2"
    refused(lambda: s.call("PUT", f"/jobs/{j}", dict(name="x", connectionId=p, databases=["a"], destinations=[{"destinationId": dest}], schedules=[dict(cron="0 1 * * *", type="incremental")])), "does not support")
def pg_physical():
    c = s.add("connections", name="pg17", kind="postgresql", settings={**P, "port": "5417", "method": "physical", "toolsPath": "/opt/pg17/17/bin"})
    j = job("phys", c, []); pg("DROP TABLE IF EXISTS t; CREATE TABLE t(id int); INSERT INTO t VALUES(1)", port=5417); s.backup(j)
    for i in (2, 3): pg(f"INSERT INTO t VALUES({i})", port=5417); s.backup(j, "incremental")
    b = s.call("GET", f"/backups?jobId={j}"); assert [x["type"] for x in b] == ["incremental", "incremental", "full"] and b[0]["size"] < b[2]["size"] / 2, b
    for i, want in ((0, "3"), (2, "1")):
        t = f"/tmp/t/pgrest{i}"; sh("rm", "-rf", t); s.restore(b[i]["id"], targetPath=t); sh("chown", "-R", "postgres", t); sh("chmod", "700", t); sh("chmod", "755", "/tmp/t")
        sh("su", "postgres", "-c", f"/opt/pg17/17/bin/pg_ctl -D {t} -o '-p 5418' -l /tmp/pgr.log -w start")
        try: assert pg("SELECT count(*) FROM t", port=5418) == want
        finally: sh("su", "postgres", "-c", f"/opt/pg17/17/bin/pg_ctl -D {t} -m immediate stop")
    refused(lambda: s.restore(b[0]["id"], targetPath="/tmp/t/pgrest0"), "not empty")
    k = s.add("jobs", name="phys keep", connectionId=c, databases=[], destinations=[{"destinationId": dest, "keepFulls": 1}]); s.backup(k); old = s.latest(k)["id"]; s.backup(k, "incremental"); s.backup(k)
    assert len(s.call("GET", f"/backups?jobId={k}")) == 1 and not os.path.exists(f"{s.data}/manifests/{old}.manifest")
def files_and_folders():
    r = "/tmp/t/src"; sh("rm", "-rf", r, "/tmp/t/filesout"); os.makedirs(r + "/a/empty"); open(r + "/a/ü.txt", "w").write("hello"); open(r + "/skip.tmp", "w").write("x"); open("/tmp/t/single.txt", "w").write("one"); open(r + "/zero", "w")
    c = s.add("connections", name="f", kind="files", settings={}); j = s.add("jobs", name="files", connectionId=c, paths=[r, "/tmp/t/single.txt"], excludes=["*.tmp"], destinations=[{"destinationId": dest}], encryptionPassword="k")
    s.backup(j); b = s.latest(j); s.restore(b["id"], targetPath="/tmp/t/filesout")
    assert sh("find", "/tmp/t/filesout", "-printf", "%P\n").split("\n") and open("/tmp/t/filesout/src/a/ü.txt").read() == "hello" and os.path.isdir("/tmp/t/filesout/src/a/empty") and not os.path.exists("/tmp/t/filesout/src/skip.tmp") and open("/tmp/t/filesout/single.txt").read() == "one"
    f = "/tmp/t/out_my/" + b["fileName"]; exe = ["dotnet", ROOT + "/src/DbBackupService/bin/Debug/net10.0/DbBackupService.dll"]
    sh(*exe, "decrypt", f, "/tmp/t/dec.zip", input="k\n"); assert "single.txt" in sh("unzip", "-l", "/tmp/t/dec.zip"); raw = bytearray(open(f, "rb").read())
    for how in ("flip", "cut"):
        open(f, "wb").write(raw[:-20] if how == "cut" else raw[:60] + bytes([raw[60] ^ 1]) + raw[61:]); assert "checksum" in s.restore(b["id"], "failed", targetPath="/tmp/t/filesout2")["error"]
        assert subprocess.run([*exe, "decrypt", f, "/tmp/t/dec2.zip"], input="k\n", capture_output=True, text=True).returncode == 1
if __name__ == "__main__": T = [mysql_incremental, mysql_plain_user, mysql_unsafe_statements, mysql_purged_logs, pg_dump, pg_physical, files_and_folders]; main([t for t in T if len(sys.argv) < 2 or t.__name__ in sys.argv[1:]])
