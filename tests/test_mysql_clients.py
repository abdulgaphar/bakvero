"""Full and incremental round trips with the client tools of other MySQL versions and MariaDB, each against its own server (in Docker)."""
from common import *
s = Service(8765); dest = s.add("destinations", name="d", kind="folder", settings={"path": "/tmp/t/out_mc"})
def tools(tag, image, names):
    """Wrappers that run the tools from an image as if they were installed here."""
    d = f"/tmp/t/tools_{tag}"; os.makedirs(d, exist_ok=True)
    for ours, theirs in names.items():
        if theirs.startswith("/"): sh("ln", "-sf", theirs, f"{d}/{ours}"); continue
        p = f"{d}/{ours}"; open(p, "w").write(f'#!/bin/sh\nexec docker run --rm -i --network host -v /tmp:/tmp --user 0 --entrypoint {theirs} {image} "$@"\n'); os.chmod(p, 0o755)
    return d
def check(tag, image, port, names, extra=(), rename=True):
    name = "srv_" + tag; subprocess.run(["docker", "rm", "-f", name], capture_output=True)
    sh("docker", "run", "-d", "--name", name, "-e", "MYSQL_ROOT_PASSWORD=pw", "-p", f"{port}:3306", image, "--server-id=7", "--log-bin=binlog", "--binlog-format=ROW", *extra)
    q = lambda sql, db="": sh("docker", "exec", name, names["mysql"], "-h127.0.0.1", "-uroot", "-ppw", "-N", *([db] if db else []), "-e", sql)
    for _ in range(90):
        try: q("SELECT 1"); break
        except AssertionError: time.sleep(.5)
    d = tools(tag, image, names)
    try:
        for ssl in ("preferred", "disabled"):
            c = s.add("connections", name=tag + ssl, kind="mysql", settings=dict(host="127.0.0.1", port=str(port), user="root", password="pw", ssl=ssl, toolsPath=d))
            q("DROP DATABASE IF EXISTS shop; CREATE DATABASE shop; CREATE TABLE shop.t(id int primary key) engine=innodb; INSERT INTO shop.t VALUES(1)")
            j = s.add("jobs", name="shop", connectionId=c, databases=["shop"], destinations=[{"destinationId": dest}], schedules=[dict(cron="0 1 1 1 *", type="incremental")])
            s.backup(j); q("INSERT INTO t VALUES(2); ALTER TABLE t ADD y int", "shop"); q("INSERT INTO t VALUES(3,3)", "shop"); r = s.backup(j, "incremental"); b = s.latest(j); assert b["type"] == "incremental", r["log"]
            q("DELETE FROM t", "shop"); s.restore(b["id"], overwrite=True); got = q("SELECT GROUP_CONCAT(id ORDER BY id) FROM t", "shop"); assert got == "1,2,3", got
            if rename: s.restore(b["id"], targetDatabase="copy", overwrite=True); assert q("SELECT COUNT(*) FROM t", "copy") == "3"
            else: assert "5.7" in s.restore(b["id"], "failed", targetDatabase="copy")["error"]
    finally: subprocess.run(["docker", "rm", "-f", name], capture_output=True)
my_names = {n: n for n in ("mysql", "mysqldump", "mysqlbinlog")}
def mysql_56(): check("m56", "mirror.gcr.io/library/mysql:5.6", 3356, my_names, rename=False)
def mysql_57(): check("m57", "mirror.gcr.io/library/mysql:5.7", 3357, {**my_names, "mysqlbinlog": "/usr/bin/mysqlbinlog"})  # The 5.7 image has no mysqlbinlog.
def mariadb_11(): check("maria", "mirror.gcr.io/library/mariadb:11", 3311, dict(mysql="mariadb", mysqldump="mariadb-dump", mysqlbinlog="mariadb-binlog"))
def new_client_old_server():
    sh("docker", "run", "-d", "--name", "srv_old", "-e", "MYSQL_ROOT_PASSWORD=pw", "-p", "3358:3306", "mirror.gcr.io/library/mysql:5.7")
    try:
        c = s.add("connections", name="old", kind="mysql", settings=dict(host="127.0.0.1", port="3358", user="root", password="pw")); time.sleep(12)
        for _ in range(60):
            try: s.call("POST", f"/connections/{c}/test"); break
            except ApiError: time.sleep(1)
        sh("docker", "exec", "srv_old", "mysql", "-uroot", "-ppw", "-e", "CREATE DATABASE shop; CREATE TABLE shop.t(id int)"); s.backup(s.add("jobs", name="o", connectionId=c, databases=["shop"], destinations=[{"destinationId": dest}]))
    finally: subprocess.run(["docker", "rm", "-f", "srv_old"], capture_output=True)
if __name__ == "__main__":
    T = [mysql_56, mysql_57, mariadb_11, new_client_old_server]; main([t for t in T if len(sys.argv) < 2 or t.__name__ in sys.argv[1:]])
