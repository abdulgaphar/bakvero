# Bakvero

A Windows program that backs up SQL Server, MySQL, MariaDB, PostgreSQL and files on a schedule, stores the backups in one or more places, and restores them. A Windows service does the work, also when nobody is signed in. The **Bakvero** app manages it.

> **This is an experiment.** It was built with Claude, an AI assistant. It has been tested on Linux against real database servers, and the setup program under Wine. Cloud drives were only tested against stand-ins.

![Overview page with sample data](docs/screenshots/overview.png)

| | |
|---|---|
| ![Edit a job](docs/screenshots/job.png) | ![Restore](docs/screenshots/restore.png) |
| ![Storage](docs/screenshots/storage.png) | ![Web access](docs/screenshots/web-access.png) |

The pictures show sample data.

## Download and guides

- **[Download the setup file](https://github.com/abdulgaphar/bakvero/releases/latest)** for 64-bit Windows
- [User guide](docs/user-guide.md): backup types, first backup, restore, storage, email codes and common problems
- [Zero-cost test guide](docs/test-guide.md): test every feature with free tools and accounts

## What it does

- **Backs up** SQL Server (also Azure SQL and Amazon RDS), MySQL, MariaDB, PostgreSQL, files and folders. Full, differential, transaction log and incremental backups, depending on the database.
- **Stores** in local and network folders, FTP, FTPS, SFTP, Amazon S3 and compatible storage, Azure Storage, Backblaze B2, OneDrive, Google Drive, Dropbox, Box and Yandex.Disk.
- **Protects** with AES-256 encryption and a one-time email code for every restore.
- **Tells you** by email, Slack, Microsoft Teams, Discord or webhook.
- **Also has** log shipping, a browser console, an HTTP API and signed updates.

## Install

1. Download `Bakvero-Setup-<version>.exe` from the [releases page](https://github.com/abdulgaphar/bakvero/releases/latest) and run it on 64-bit Windows 10, Windows Server 2016 or later. It installs the app and the service. The file is not signed, so Windows SmartScreen warns about it.
2. Open **Bakvero** from the Start menu. There is no password. Windows asks for administrator approval instead, because the app can read every backup.
3. Add a source, a storage place and a job, choose **Run now**, and try a restore.

To upgrade, run the newer setup file. Settings and history stay. The service keeps its internal name, `DbBackupService`. To remove the program, use Windows Settings, Apps. Settings and history stay in `C:\ProgramData\DbBackupService`.

For an unattended install, run the setup file with `/S`. Exit code 0 means that the service is running.

MySQL and PostgreSQL also need their client tools (`mysqldump`, `mysql`, `mysqlbinlog`, or `pg_dump`, `pg_restore`, `pg_basebackup`, `pg_combinebackup`), of the same version as the server or newer. The service finds usual install folders by itself. For others, set the bin folder on the source. SQL Server needs nothing extra.

## What each database needs

| Database | Backups | Needs |
|---|---|---|
| SQL Server | Full, differential, transaction log | `BACKUP` rights. Log backups need the FULL recovery model. A remote server needs a shared backup folder |
| Azure SQL, Amazon RDS for SQL Server | Full (bacpac) | Set the method to bacpac. For a consistent copy, export while nothing is writing |
| MySQL, Amazon RDS for MySQL | Full, incremental from binary logs | Incremental needs `log_bin`, `binlog_format=ROW` and the RELOAD and REPLICATION SLAVE rights. RDS does not allow `FLUSH BINARY LOGS` on every version, so test incremental there first |
| PostgreSQL, dump method | Full, per database | |
| PostgreSQL, physical method | Full and incremental, whole server | A user with REPLICATION. Incremental needs PostgreSQL 17 or later with `summarize_wal = on` |

MySQL databases must use InnoDB tables for a consistent backup without locks.

## How it behaves

- **Chains.** A differential, log or incremental backup is only taken when it can be restored. When another tool has broken the chain, the service takes a full backup instead and says so in the log.
- **Restores.** Everything is downloaded, checked against its checksum and unpacked before the target is touched. Bacpac and PostgreSQL dump restores replace the old database only after the new one is complete. Native SQL Server and MySQL restores overwrite it directly, so a failure part way leaves it unusable.
- **MySQL incremental restore** filters the binary log by database. If a schema change names another database directly, the service takes a full backup instead. It refuses to restore under a new name when the replay would change the original.
- **PostgreSQL physical restore** creates a data directory in an empty folder. You start PostgreSQL on it yourself.
- **Expiry.** A full backup and everything that depends on it expire together. The newest set always stays.
- **Files in use** by a program that locks them exclusively are skipped and reported. Volume shadow copies are not used.
- **Service downtime.** A scheduled task checks the service every five minutes. If the whole computer may go down, also set a heartbeat address in Settings.

## Encryption

Backups can be encrypted with AES-256-GCM. **Keep the password somewhere else too.** The settings are tied to this computer, so if it is lost, you need the password:

    DbBackupService.exe decrypt backup.zip.aes backup.zip

Without encryption, a backup is a plain zip with a `.bak`, `.bacpac`, `.sql`, `.dump` or your files inside.

## Cloud drives

OneDrive, Google Drive, Dropbox, Box and Yandex.Disk need an app that you register with the provider. Use the redirect address `http://localhost:8750/oauth/callback`, enter the client ID and secret, save, then choose **Connect account**.

## Security

- The app talks to the service over a local channel that only administrators can open.
- Settings are encrypted with Windows DPAPI, and setup limits `C:\ProgramData\DbBackupService` to administrators.
- Every restore and every web sign-in needs a one-time code sent by email, also for programs that use the API key. Set the mailbox up under **Email codes**. Eight recovery codes work when mail does not. Log shipping restores to its standby server without codes, because it runs unattended.
- Somebody with administrator rights on the computer can still restore a stored backup file with other tools. Turn on encryption and keep the password safe to prevent that.
- Web access is off. You can turn it on under **Web access** with a password of your choice. It then answers at http://localhost:8750 on this computer only. To reach it from elsewhere, set the `DBBACKUP_URL` environment variable and put an HTTPS proxy in front.

## API

Create a key in Settings and send it as `Authorization: Bearer <key>`. All paths start with `/api/v1`.

| Request | Does |
|---|---|
| `GET /jobs`, `POST /jobs`, `PUT /jobs/{id}`, `DELETE /jobs/{id}` | Manage jobs. The same four exist for `/connections`, `/destinations` and `/notifiers` |
| `POST /jobs/{id}/run` with `{"type":"full"}` | Starts a backup: `full`, `differential`, `log` or `incremental` |
| `GET /runs?jobId=&status=&from=&to=&limit=`, `GET /runs/{id}`, `POST /runs/{id}/cancel` | History, newest first, one run with its log, cancel. For the next page, send the oldest `startedUtc` you have as `to` |
| `GET /backups?jobId=&database=&limit=`, `GET /backups/{id}/plan` | Stored backups, and the files a restore would use |
| `POST /backups/{id}/restore` with `{"targetDatabase":"copy","overwrite":false}` | Starts a restore. Send the same body to `/backups/{id}/restore/code` first, then add the emailed `code`. Optional: `connectionId`, `stopAt`, `targetPath`, `ignoreOwners` |
| `GET /healthz` (no key) | Health check |

## Build

`deploy/build-release.sh` builds the setup file. It needs the .NET 10 SDK, NSIS 3 and Python 3, and stops when a new component has a licence that nobody has reviewed. `deploy/make-update.sh` signs an update for the built-in updater, which installs only setup files signed with your key.

Keep `Microsoft.SqlServer.DacFx` at 162.x. Version 170 brings in a preview component that may not be redistributed.

[tests/README.md](tests/README.md) explains the tests.

## Licence

Bakvero's own code is under the [MIT License](LICENSE). The packages it uses have their own licences. `deploy/notices.py` lists them in the setup file. If you share a setup file, keep `deploy/LICENSE.txt` in it, because the Microsoft components need its terms.

SQL Server, Azure, MySQL, PostgreSQL and other product names belong to their owners. Bakvero is not connected with them.
