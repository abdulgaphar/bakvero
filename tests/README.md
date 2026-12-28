# Tests

These tests run the real service against real servers and check restored data, not just exit codes.

They expect these on the same machine:

| Server | Address | Notes |
|---|---|---|
| SQL Server 2022 container named `mssql` | localhost:11433 | `sa` password as in `common.py`, `/tmp/t/sqlbak` mounted at `/backup` |
| MySQL 8 | 127.0.0.1:3306 | binary logging on, user `bk` |
| PostgreSQL 16 | 127.0.0.1:5432 | user `postgres`, password `pg` |
| PostgreSQL 17 in `/opt/pg17/17` | 127.0.0.1:5417 | `summarize_wal = on` |
| vsftpd with TLS, OpenSSH | localhost:2121, localhost:2222 | user `ftpt` |
| moto (S3) and Azurite (Azure) | 127.0.0.1:5555, 127.0.0.1:10000 | bucket `bkt` |

Build first, then run a file, or name single tests: `python3 test_sqlserver.py chain`.

`test_mysql_clients.py` also needs Docker, and checks MySQL 5.6, 5.7 and MariaDB with their own client tools. `test_desktop.py` drives the desktop app without a screen and saves pictures in `/tmp/t/shots`. Build it first with `dotnet build tests/DesktopTests`.

The cloud drive tests talk to `fake_cloud.py`, which follows the providers' documentation. They do not prove that the real services accept the requests.
