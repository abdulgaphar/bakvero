# Bakvero zero-cost test guide

For version 0.3.1. Prices and free offers read on 23 December 2026

## What you can test for 0 cents

Most of Bakvero can be tested free on one Windows PC. Four things cannot be fully tested without a payment card or a work account: OneDrive Personal, OneDrive Business, Azure SQL and real Azure Storage.

| Feature | Free way to test it | Card needed? | Full test? |
| --- | --- | --- | --- |
| SQL Server | [Developer or Express edition](https://www.microsoft.com/en-us/sql-server/sql-server-downloads) | No | Yes |
| MySQL | [Community Server 8.4](https://dev.mysql.com/downloads/mysql/8.4.html) | No | Yes |
| PostgreSQL | [Windows installer](https://www.postgresql.org/download/windows/) | No | Yes |
| Files, local folder, network folder | Your own PC | No | Yes |
| FTP, SFTP, S3-compatible | rclone on your own PC | No | Yes |
| FTPS | FileZilla Server on your own PC | No | Yes, but not tried yet |
| Email codes and email alerts | Mailpit on your own PC, then Gmail | No | Yes |
| Google Drive | [Standard tier of the Drive API](https://developers.google.com/workspace/guides/quota-pricing) | No | Yes. In testing mode you must [sign in again after 7 days](https://support.google.com/cloud/answer/15549945) |
| Dropbox | [Basic plan, 2 GB](https://help.dropbox.com/plans/dropbox-basic-faq) | The page does not say | Yes |
| Box | [Free developer plan, 10 GB, 250 MB per file](https://developer.box.com/guides/getting-started/free-developer-plan) | Signup lists only name, email and password | Yes |
| Yandex.Disk | [Register an app](https://yandex.com/dev/disk-api/doc/en/concepts/quickstart) | None mentioned | Yes |
| Backblaze B2 | [First 10 GB](https://www.backblaze.com/blog/free-isnt-always-free-a-guide-to-free-cloud-tiers/) (2022 article) | [No](https://www.backblaze.com/sign-up/cloud-storage-v2) | Yes |
| Slack | [Incoming webhook](https://docs.slack.dev/messaging/sending-messages-using-incoming-webhooks) | None mentioned | Yes |
| Amazon S3, RDS | [AWS free plan](https://docs.aws.amazon.com/awsaccountbilling/latest/aboutv2/free-tier-plans.html), up to 6 months | [AWS may ask for one](https://aws.amazon.com/free/free-tier-faqs/) | Only if AWS lets you in without a card |
| Teams | [Workflows webhook](https://support.microsoft.com/en-us/workflows/send-messages-in-teams-using-incoming-webhooks), no premium licence | Not stated | Only if your account has Workflows |
| Azure Storage | Azurite on your own PC | No | Partly: same protocol, not the real cloud |
| Azure SQL | [Azure free account](https://azure.microsoft.com/en-us/pricing/purchase-options/azure-account) | **Yes**, to check identity | Partly: test the export method on local SQL Server |
| OneDrive Personal and Business | [App registration needs a directory](https://learn.microsoft.com/en-us/answers/questions/6042112/) | **Yes**, unless you already have a work account that may register apps | No |

**To stay at 0 cents:** do not add a card, and do not move an AWS account to the paid plan. If a signup page asks for a card, stop and mark that test Not tested.

## Prepare the PC

Use a test PC or test databases only, never a live customer database. Install only what you want to test.

1. Create the folder `C:\BakveroTest` with the subfolders `files`, `backups`, `share`, `restore`, `s3\bakvero-test`, `sftp`, `ftp` and `tools`. Put a few documents and one file larger than 50 MB in `files`.
2. Download [Mailpit for Windows](https://github.com/axllent/mailpit/releases/latest/download/mailpit-windows-amd64.zip), a mail catcher. Unzip it into `tools` and run `mailpit.exe`. Open http://localhost:8025 and leave it open. Every test email arrives there.
3. Download [rclone for Windows](https://github.com/rclone/rclone/releases/download/v1.75.1/rclone-v1.75.1-windows-amd64.zip), which acts as an S3, SFTP and FTP server. Unzip it into `tools`.
4. Install SQL Server Developer or Express. Turn on SQL Server and Windows sign-in (mixed mode) and give `sa` a password.
5. Install MySQL Community Server 8.4 and PostgreSQL 17 or 18. Note the passwords.

### Sample data

SQL Server, in SQL Server Management Studio or `sqlcmd`:

```sql
CREATE DATABASE BakveroTest;
GO
ALTER DATABASE BakveroTest SET RECOVERY FULL;
GO
USE BakveroTest;
CREATE TABLE orders (id INT PRIMARY KEY, note NVARCHAR(50));
INSERT INTO orders VALUES (1, N'first');
```

MySQL, in the MySQL command line:

```sql
CREATE DATABASE bakvero_test;
USE bakvero_test;
CREATE TABLE orders (id INT PRIMARY KEY, note VARCHAR(50));
INSERT INTO orders VALUES (1, 'first');
SHOW VARIABLES WHERE Variable_name IN ('log_bin', 'binlog_format');
```

Incremental backups need `log_bin` = ON and `binlog_format` = ROW.

PostgreSQL, in pgAdmin. Run each statement by itself, and create the table inside `bakvero_test`:

```sql
CREATE DATABASE bakvero_test;
ALTER SYSTEM SET summarize_wal = on;
SELECT pg_reload_conf();
```

```sql
CREATE TABLE orders (id INT PRIMARY KEY, note TEXT);
INSERT INTO orders VALUES (1, 'first');
```

## Core tests: do these first

These steps cover installation, email codes, one backup and one restore. If one fails, stop and [open an issue](https://github.com/abdulgaphar/bakvero/issues) with the message on the screen.

1. Download `Bakvero-Setup-0.3.1.exe` from the [releases page](https://github.com/abdulgaphar/bakvero/releases/latest) and run it. Windows SmartScreen warns because the setup is not signed yet. Choose **More info**, then **Run anyway**.
2. Open **Bakvero** from the Start menu and accept the administrator question.
3. Open **Email codes**, choose **Set up** and enter: server `127.0.0.1`, port `1025`, security None, no user or password, from `bakvero@test.local`, to `me@test.local`.
4. Read the six digits in Mailpit, enter them and save the eight recovery codes.
5. Under **Sources**, add **Files and folders**.
6. Under **Storage**, add **Local folder** with `C:\BakveroTest\backups`.
7. Under **Backup jobs**, create a job for `C:\BakveroTest\files` and run it.
8. Under **Restore**, restore the newest backup into `C:\BakveroTest\restore`. Enter the code from Mailpit.

- [ ] Setup finishes and the app shows **Service running**
- [ ] The app opens without a password
- [ ] The email code arrives and **Codes are on** appears
- [ ] The backup succeeds and a zip file is in `backups`
- [ ] The restore does not start before a code is entered
- [ ] The restored files are the same as the originals
- [ ] After a PC restart, the service runs again by itself

## Database tests

The same method works for every database: back up, change the data, back up again, restore as a copy, and compare the rows.

1. Add the source with the settings below.
2. Create a job and run a **full** backup.
3. Add a second row: `INSERT INTO orders VALUES (2, 'second');`
4. Run the second backup type from the table.
5. Restore the newest backup **as a copy**, then run `SELECT * FROM orders;` in the copy. Two rows must be there.
6. Restore the full backup as another copy. Only the first row must be there.

| Source | Settings | Second backup type |
| --- | --- | --- |
| SQL Server | `localhost`, or `localhost\SQLEXPRESS` for Express. User `sa`. Tick **Trust the server certificate** | Differential, then a third row and a transaction log backup |
| SQL Server, export file | Same, with the method **Export file (full only)**. This is the method that Azure SQL and RDS use | Full only |
| MySQL or MariaDB | `127.0.0.1`, port 3306, user `root` | Incremental |
| PostgreSQL databases | `127.0.0.1`, port 5432, user `postgres` | Full only |
| PostgreSQL server | Same. It backs up the whole server | Incremental, version 17 or later |

A PostgreSQL server restore creates a data folder in an empty folder. It does not change the running server. You start PostgreSQL on that folder yourself to check the rows.

- [ ] SQL Server full, differential and log
- [ ] SQL Server restore to an earlier moment, with **Stop at an earlier moment**
- [ ] SQL Server export file
- [ ] MySQL full and incremental
- [ ] PostgreSQL databases full
- [ ] PostgreSQL server full and incremental
- [ ] **All databases, including ones added later**: create a new database, run the job, and see it in the backup
- [ ] **Log shipping** in the job, with the same SQL Server as the standby and a name ending such as `_standby`: the standby database appears and gets new rows

## Storage tests

For each storage place: add it, choose the connection test, run a backup to it, and restore from it.

### On your own PC

Open one PowerShell window per server, in the folder that holds `rclone.exe`. Close the window to stop the server. The address `127.0.0.1` keeps them closed to other computers.

```powershell
.\rclone serve s3 --addr 127.0.0.1:9000 --auth-key test,testsecret C:\BakveroTest\s3
.\rclone serve sftp --addr 127.0.0.1:2022 --user test --pass test C:\BakveroTest\sftp
.\rclone serve ftp --addr 127.0.0.1:2100 --user test --pass test --vfs-cache-mode writes C:\BakveroTest\ftp
```

| Storage in Bakvero | Settings |
| --- | --- |
| S3-compatible | Endpoint `http://127.0.0.1:9000`, bucket `bakvero-test`, region `us-east-1`, access key `test`, secret key `testsecret` |
| SFTP | Host `127.0.0.1`, port 2022, user `test`, password `test` |
| FTP | Host `127.0.0.1`, port 2100, user `test`, password `test` |
| FTPS | [FileZilla Server](https://filezilla-project.org) with a test user. Enter the SHA-256 fingerprint of its certificate. Do not use rclone here: its FTPS server failed with Bakvero in a test |
| Network folder, NAS | Share `C:\BakveroTest\share` in Windows and enter `\\localhost\share`, with a Windows user name and password. A PIN does not work |
| Azure Storage | Install Node.js, run `npx azurite --location C:\BakveroTest\azure`, and create a container in the free [Azure Storage Explorer](https://learn.microsoft.com/en-us/azure/storage/common/storage-explorer-emulators). Copy the emulator’s connection string from there |

- [ ] S3-compatible
- [ ] SFTP
- [ ] FTP
- [ ] FTPS
- [ ] Network folder
- [ ] Azure Storage with Azurite

### Free cloud accounts

Register an app with the provider and give it the redirect address `http://localhost:8750/oauth/callback`. Enter the client ID and secret in Bakvero, save, then choose **Sign in**. Use small backups, so that you stay inside the free space.

- [ ] Google Drive: create a project, turn on the Drive API, create an OAuth client and add yourself as a test user. Allow `drive.file`
- [ ] Dropbox: allow `files.content.write` and `files.content.read`
- [ ] Box: allow reading and writing files
- [ ] Yandex.Disk: allow reading and writing on the disk. If the backup is refused, the permission is missing
- [ ] Backblaze B2: create a bucket and an application key. Do not add a payment method
- [ ] Amazon S3: only if AWS does not ask for a card

OneDrive Personal and Business stay **Not tested**, unless you have a work account that may register apps.

## Alerts, schedules, encryption, web access and API

All of these can be tested on your own PC. Slack, Discord and Teams also need an account with them.

### Alerts

- [ ] Email: under **Alerts**, add Email with the same Mailpit settings. The test message appears in Mailpit
- [ ] Slack: create an incoming webhook, paste its address and send a test
- [ ] Discord: create a webhook in your own server’s channel settings and send a test. Discord’s current terms were not checked
- [ ] Teams: only if your account has Workflows
- [ ] Real mailbox: change the email code settings to Gmail, `smtp.gmail.com`, port 587, STARTTLS. Use an [app password](https://support.google.com/accounts/answer/185833), which needs 2-Step Verification. The change itself asks for a code from Mailpit
- [ ] Webhook: run the PowerShell lines below, then add a Webhook with `http://localhost:9999/`. The message appears in the window

```powershell
$l = [System.Net.HttpListener]::new(); $l.Prefixes.Add('http://localhost:9999/'); $l.Start()
$c = $l.GetContext(); [IO.StreamReader]::new($c.Request.InputStream).ReadToEnd()
$c.Response.Close(); $l.Stop()
```

### Schedules and keeping

- [ ] Set a job to run every few minutes, close the app and wait. New backups appear in **History**
- [ ] Keep one backup set and run two full backups. The older one goes away

### Encryption

- [ ] Turn on encryption in a job, back up and restore. The restore works
- [ ] In an administrator window in `C:\Program Files\DbBackupService`, run `DbBackupService.exe decrypt <backup.zip.aes> <backup.zip>`. With the right password the zip opens. With a wrong one it is refused

### Web access

- [ ] Turn on **Web access** with a password. http://localhost:8750 asks for the password, then for an emailed code
- [ ] Turn it off. The page says that web access is off

### API

Create a key in **Settings**, then run this in PowerShell:

```powershell
$h = @{ Authorization = 'Bearer YOUR-KEY' }
$jobs = Invoke-RestMethod http://localhost:8750/api/v1/jobs -Headers $h
$jobs
Invoke-RestMethod "http://localhost:8750/api/v1/jobs/$($jobs[0].id)/run" -Method Post -Headers $h -ContentType 'application/json' -Body '{"type":"full"}'
```

- [ ] The jobs are listed and the backup starts
- [ ] With a wrong key, the request is refused

## Failure tests

A backup product is judged by what it does when something breaks. Each test must end with a clear message, never a silent failure.

| Do this | Expected result |
| --- | --- |
| Enter a wrong database password and test the source | A clear sign-in error |
| Close the SFTP window, then run its job | The run fails and an alert arrives in Mailpit |
| Enter a wrong code for a restore | Refused, and nothing is restored |
| Enter five wrong codes | That code stops working and you need a new one |
| Use an emailed code a second time | Refused |
| Use one recovery code, then the same one again | It works once only |
| Close Mailpit, then restore | The code cannot be sent. A recovery code still works |
| Run a job every minute (cron `* * * * *`) with a source that takes longer than a minute | Some runs show **Skipped**, because the run before had not finished |
| Stop `DbBackupService` in Windows Services | The app says that the service is not running. An alert arrives within about five minutes |
| Start the service again | The app works again, with all jobs still there |
| Change a few bytes in a backup file, then restore it | Refused, and the target is not touched |

## Clean up, and what has been checked

1. Remove the test jobs, storage places and alerts in Bakvero.
2. If you keep Bakvero, change the email codes from Mailpit to a real mailbox first. Anybody at the PC can read Mailpit.
3. Remove the Windows share, close the rclone, Azurite and Mailpit windows, and delete the test databases and `C:\BakveroTest`.
4. Delete the test apps, buckets and keys at the cloud providers. Close the AWS account if you opened one.
5. To remove Bakvero, use Windows Settings, Apps. Settings and history stay in `C:\ProgramData\DbBackupService`.

### What has already been run

- **On 23 December 2026, with Bakvero 0.3.0 on Linux:** email codes through Mailpit 1.35.1. Backup and restore of 70 MB through rclone 1.75.1 (S3, SFTP and FTP) and Azurite 3.38.0.
- **Earlier, on Linux with real database servers:** SQL Server, MySQL and PostgreSQL backups and restores.
- **Not run yet:** this guide on real Windows, FileZilla Server, a real mailbox, any real cloud account, Slack, Discord and Teams. The PowerShell lines are also not run yet.
- **Not covered here:** automatic updates, because they need your own signing key and a web address for the update file.

The free offers were read on 23 December 2026, some from copies a few days old. Check the signup page before you start, because offers change.
