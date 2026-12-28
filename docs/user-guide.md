# Bakvero user guide

Version 0.3.1

## Backup types explained

A **full backup** is a complete copy of a database. The other types store only changes, so they are smaller and faster, but they need a full backup to restore.

| Type | What it stores | What a restore needs | Available for |
| --- | --- | --- | --- |
| Full | Everything | Only itself | All sources |
| Differential | Everything changed since the last full backup | The full backup and the newest differential | SQL Server |
| Incremental | Everything changed since the last backup of any type | The full backup and every incremental after it | MySQL, MariaDB, PostgreSQL server (version 17 or later) |
| Transaction log | Every change, in order, since the last log backup | The full backup, the newest differential if there is one, and every log after it | SQL Server |

Think of a book. A full backup is a photocopy of the whole book. A differential is one list of all corrections since that photocopy, rewritten each night. An incremental is a new small list each night, holding only that day’s corrections.

For example, with one full backup on Sunday and a smaller backup each night, a restore of Thursday needs:

| Kind of nightly backup | Files needed |
| --- | --- |
| Differential | 2: Sunday's full and Thursday's differential |
| Incremental | 5: Sunday's full and the incrementals of Monday, Tuesday, Wednesday and Thursday |

Differentials grow each night, but a restore needs only the newest one. Incrementals stay small, but a restore needs all of them.

Bakvero finds the files that a restore needs and applies them in the right order. If one file in the chain is lost, the backups after it cannot be restored. That is why you should take a new full backup regularly and store it in two places.

### Which type to choose

| Your situation | Good start |
| --- | --- |
| Small database, and losing one day is acceptable | Full every night |
| Small database that changes all day | Full every 6 hours |
| Large SQL Server database | Weekly full, nightly differential |
| SQL Server where every order counts | Nightly full, logs every 15 minutes |
| MySQL or MariaDB with changes all day | Nightly full, hourly incremental |

The time between two backups is the most work you can lose. With a log backup every 15 minutes, that is about 15 minutes.

## Install and make your first backup

Bakvero has two parts. The **service** runs the backups, also when nobody is signed in. The **app** is where you set them up.

![The Overview page with sample data](screenshots/overview.png)

### Install

1. Download `Bakvero-Setup-0.3.1.exe` from the [releases page](https://github.com/abdulgaphar/bakvero/releases/latest) and run it on 64-bit Windows 10, Windows Server 2016 or later.
2. If Windows shows a blue SmartScreen warning, choose **More info**, then **Run anyway**. The setup file is not signed yet.
3. Accept the terms and finish. Setup installs and starts the service.
4. Open **Bakvero** from the Start menu. Windows asks for administrator approval. The app has no password of its own.

To upgrade from an older version, run the new setup file. Your sources, storage, jobs and history stay.

### First backup

1. Under **Sources**, choose your database type. Enter the server, user and password, choose **Test**, then **Save**.
2. Under **Storage**, choose where backups go, such as **Local folder**. Choose **Test**, then **Save**.
3. Under **Email codes**, set up the mailbox that receives one-time codes. You need them to restore.
4. Under **Backup jobs**, choose **New job**. Name it, pick the source and databases, choose a schedule, tick the storage, then **Save job**.
5. Choose **Run now**, then **Full backup**. The log should end with **Succeeded**.
6. Under **Restore**, restore the backup as a copy and look at the data. A backup is proven only after a restore.

![A job with its source, schedule and storage](screenshots/job.png)

## Schedules and keeping backups

A job can have several schedules, one for each backup type. Start from a ready-made plan in the job, then adjust it.

- **How often:** every few minutes, every few hours, every day, every week or every month. **Cron expression** allows any other pattern.
- **Run on schedule:** untick it to pause the job. **Run now** still works.
- **If the computer was off, run missed backups when it starts:** Bakvero catches up after a restart.
- **All databases, including ones added later:** new databases are included without editing the job.

### How long backups stay

Each storage place has its own **Keep** setting. For example, keep 14 days on a local disk and 90 days in the cloud.

A full backup and everything that depends on it expire together. The newest restorable set always stays, even when it is older than the limit.

When a differential, log or incremental backup could not be restored, Bakvero takes a full backup instead and says so in the log. This happens, for example, after another program has made its own backup.

## Restore

Every restore needs a one-time code from your mailbox, so nobody can overwrite a database unnoticed.

1. Under **Restore**, choose the database, then the moment you want. **Restore newest backup** picks the latest.
2. Choose **Restore as a copy, and leave the original alone**, or **Replace the original database**. A copy is the safe choice when you are unsure.
3. Choose **Continue**. Bakvero emails you a six-digit code. The email says what is restored and where.
4. Enter the code and choose **Restore**. The log shows progress and how the restore was approved.

![The Restore page: databases on the left, restore points on the right](screenshots/restore.png)

![The panel that asks for the emailed code before a restore](screenshots/restore-code.png)

A code works once, for ten minutes, and only for the restore you entered. After five wrong tries you need a new code.

### Go back to an exact moment

Suppose somebody deleted orders at 14:05. Pick the first log or MySQL incremental backup made after 14:05, and enter `2026-12-22 14:04` under **Stop at an earlier moment**. The time is the clock of the database server.

### What to know before you replace a database

- Bakvero downloads and checks every file before it changes anything.
- PostgreSQL dumps and bacpac files replace the old database only after the new one is complete.
- SQL Server native backups and MySQL backups overwrite the database directly. If such a restore stops part way, the database is unusable until you restore again.
- A PostgreSQL server backup is restored into an empty folder. You start PostgreSQL on that folder yourself.
- The next backup after a restore is a full backup.

## Sources

| Source | Backup types | What it needs |
| --- | --- | --- |
| SQL Server | Full, differential, transaction log | `BACKUP` rights. Log backups need the FULL recovery model |
| Azure SQL, Amazon RDS for SQL Server | Full, as an export file | For a consistent copy, export while nothing is writing |
| MySQL, MariaDB | Full, incremental | `mysqldump`, `mysql` and `mysqlbinlog` on this computer. Incremental needs `log_bin`, `binlog_format=ROW`, and the RELOAD and REPLICATION SLAVE rights |
| Amazon RDS for MySQL | Full, incremental | As MySQL. Test incremental first, because some RDS versions do not allow it |
| PostgreSQL databases | Full, one file per database | `pg_dump` and `pg_restore` on this computer |
| PostgreSQL server | Full, incremental, whole server | A user with REPLICATION. Incremental needs version 17 or later with `summarize_wal = on` |
| Files and folders | Full | Read rights for the Windows account of the service |

- **Database tools:** Bakvero finds MySQL and PostgreSQL tools in their usual install folders. Otherwise, enter the folder under **More options**. Use tools of the server’s version or newer.
- **SQL Server on another computer:** Bakvero needs a shared folder that both computers can open. Enter it under **More options**.
- **MySQL tables:** use InnoDB. Other table types can change during a backup.
- **Files in use:** a file that another program has locked is skipped and listed in the log.

## Storage

Store each backup in at least two places, one of them outside your building. One job can use several.

| Storage | What you enter |
| --- | --- |
| Local folder | A folder on this computer |
| Network folder, NAS | A share such as `\\nas\backups`, and its user if it has one |
| FTP, FTPS | Host, user and password. Plain FTP sends the password unprotected, so prefer FTPS |
| SFTP | Host, user, and a password or private key |
| Amazon S3, Backblaze B2 | Bucket, region, access key and secret key |
| S3-compatible (MinIO, Wasabi, Cloudflare R2) | The same, and the endpoint address |
| Azure Storage | Connection string and container |
| OneDrive, Google Drive, Dropbox, Box, Yandex.Disk | Client ID and secret of an app you register with the provider |

### Connect a cloud drive

1. Register an app on the provider’s developer site. Give it the redirect address that Bakvero shows, normally `http://localhost:8750/oauth/callback`.
2. Copy the client ID and secret into Bakvero and save.
3. Sign in when the browser opens, and allow access.

## Encryption, alerts and standby server

### Encrypt backups

In the job, tick **Encrypt backups with AES-256** and enter a password. Keep that password somewhere else too. Without it, nobody can open the backups on another computer.

To open an encrypted file without the app, run this in the Bakvero program folder:

```
DbBackupService.exe decrypt backup.zip.aes backup.zip
```

### Alerts

Under **Alerts**, add email, Slack, Microsoft Teams, Discord or a webhook. Choose whether each one hears about successful backups, failures, or servers that stop answering. Then tick the alert in each job.

A scheduled task checks every five minutes that the service itself is running. If the whole computer may go down, enter an **Outside monitor address** from a monitoring website.

### Standby server (log shipping)

For SQL Server, a job can restore every log backup to a second server, ready to take over. In the job, tick **Keep a standby copy of each database on another server**. These restores run on schedule, so they do not ask for a code.

## Email codes and web access

### Set up email codes

Every restore and every web sign-in needs a code from your mailbox.

1. Under **Email codes**, enter your mail server, its user and password, and your own mailbox under **Send codes to**. Your mail provider lists the server settings.
2. Choose **Send a code to this address**, then enter the code from the email.
3. Save the eight recovery codes, away from this computer. Each works once instead of an emailed code, for example when mail is down.

![The Email codes page](screenshots/email-codes.png)

To change the mailbox later, you need a code from the old mailbox or a recovery code.

Codes protect restores made with Bakvero. An administrator of the computer could still restore a stored backup file with other tools. Encrypt your backups to prevent that.

### Turn on web access

1. Under **Web access**, enter a password of at least 10 characters twice, and choose **Turn on web access**.
2. Choose **Open in browser**, or open `http://localhost:8750` on the same computer.
3. Enter the password, then the code from your email.

![The Web access page](screenshots/web-access.png)

You stay signed in until 12 hours pass without use. Changing the password signs out every browser. **Turn off** closes web access at once.

Web access works only on the computer where Bakvero runs. To open it from other computers, your IT administrator sets the `DBBACKUP_URL` environment variable and puts an HTTPS proxy in front.

## Settings, moving and problems

### Settings

- **Work folder:** needs free space for one uncompressed backup.
- **Keep history for this many days:** affects the history list, not the backups.
- **API key:** lets your own programs start backups and read the history. A restore through the API also needs an emailed code.
- **Updates:** installs only setup files signed with your own key.

### Prepare for losing the computer

Bakvero’s settings are tied to this computer. Keep these somewhere else: the encryption passwords, the recovery codes, and the sign-in details of your storage. Without encryption, each stored file is a normal zip with the `.bak`, `.bacpac`, `.sql` or `.dump` file inside, so you can restore it with the database’s own tools.

### Common problems

| What you see | What to do |
| --- | --- |
| The backup service is not running | Choose **Start service** in the app. If it fails, run the setup file again |
| Unknown value to --ssl-mode: ‘PREFERRED’ | Upgrade. Versions 0.2 and later work with old MySQL tools |
| A database tool is not found | Install the MySQL or PostgreSQL client tools, or enter their folder under **More options** |
| Access denied | Check the user, the password and the rights in the sources table |
| The code could not be sent | Check the mail server under **Email codes**, or use a recovery code |
| A full backup ran instead of an incremental one | Read the log. The chain was broken, and a full backup starts a new one |
| Web access asks you to set up email codes | Set them up in the app under **Email codes** first |
