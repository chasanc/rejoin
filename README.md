# Rejoin

<p align="center"><img src="docs/banner.png" alt="Salesforce and SQL Server in step, then 2 hours without a sync, then in step again" width="640"></p>

[![build](https://github.com/chasanc/rejoin/actions/workflows/build.yml/badge.svg)](https://github.com/chasanc/rejoin/actions/workflows/build.yml)

Rejoin is a .NET 10 service that keeps members and their certifications in step between Salesforce and SQL Server, in both directions. You can stop it, change data on both sides and start it again. The hard part is that nothing may be lost or applied twice, an old change must not overwrite a newer one, and a change sent to one side must not come back as an endless loop.

Rejoin is a PoC, not a product. I built it to show how I approach a two-way Salesforce integration: what can go wrong, how the service recovers, and how to check that nothing was lost. The [known limits](#known-limits) are listed below.

The proof: stop the service, change 500 records in Salesforce and 20 in SQL Server, start it, and the `compare` command finds nothing missing, duplicated or different. Measured on 2026-12-29 with a real Salesforce Developer Edition org: three runs in a row, 12 to 15 seconds to catch up, one of them with the service killed again while catching up.

![The status page: state of both workers, row counts and recent changes](docs/status-page.jpg)

## How it works

Salesforce publishes each change to a record as an event (Change Data Capture), which Rejoin reads over gRPC (the Pub/Sub API). Each event carries a replay ID, its position in the stream. Salesforce keeps events for about 72 hours, so after a stop Rejoin continues from the last saved replay ID. SQL-side changes wait in an outbox, a table of updates still to be sent.

```mermaid
flowchart TB
    subgraph SF["Salesforce"]
        records[("Contact, Certification__c<br/>Apex trigger guards SQL-owned fields")]
        events["Change events<br/>kept about 72 hours"]
        rest["REST API"]
        records --> events
        records <--> rest
    end

    subgraph RJ["Rejoin (.NET 10)"]
        inbound["Inbound worker<br/>events and full copy"]
        outbound["Outbound worker"]
    end

    subgraph DB["SQL Server 2022"]
        tables[("Members, Certifications<br/>Change log, replay ID")]
        outbox[("Outbox")]
        tables -- "SQL trigger" --> outbox
    end

    events -- "Pub/Sub API (gRPC)" --> inbound
    rest -- "full copy, single records" --> inbound
    rest <-- "PATCH SQL-owned fields" --> outbound
    inbound -- "one transaction per event" --> tables
    outbound <-- "read rows, mark sent or failed" --> outbox
```

Each field has one owner, so there are no conflicts to resolve:

| Record | Salesforce owns | SQL Server owns |
|---|---|---|
| Member (`Contact`) | first name, last name, email, country | nothing |
| Certification (`Certification__c`) | number, member, certificate type, issue date | status, credit hours, expiry date |

A new certification starts in SQL Server with the values Salesforce has. After that, only SQL Server changes the fields it owns, and an [Apex trigger](salesforce/force-app/main/default/triggers/CertificationTrigger.trigger) stops people from editing them in Salesforce.

The rules that keep it correct:

- **Data and replay ID are saved in one transaction.** Saved separately, a crash between the two would lose or repeat a change.
- **An older event never overwrites a newer row.** Events can be read again, and a row may already be newer because Rejoin fetched the record directly. A unique index also stops one event from being applied twice.
- **Incoming changes never write SQL-owned fields.** Salesforce reports Rejoin's own updates as events too. Ignoring those values is what prevents a loop.
- **A SQL trigger fills the outbox** when a SQL-owned field really changes, so an edit made directly in SQL is caught too.
- **When single changes are not enough, everything is copied again.** This happens on the first start, when Salesforce rejects the saved replay ID, and when it reports too many changes to list. Rows that Salesforce no longer returns are marked deleted, never erased.

## Run it yourself

You need Linux (the scripts are bash with GNU tools), the .NET 10 SDK, Docker, the Salesforce CLI (`sf`), `jq`, `openssl` and a free [Salesforce Developer Edition](https://developer.salesforce.com/signup) org.

### Salesforce setup

1. Connect the CLI with your admin user: `sf org login web --alias rejoin`
2. Deploy the objects, fields, permission sets, Apex and change event settings from [`salesforce/`](salesforce):
   `sf project deploy start --source-dir salesforce/force-app -o rejoin`
3. Let your admin user see the new fields. A permission set is a named bundle of rights:
   `sf org assign permset --name Rejoin_Staff -o rejoin`
4. Create the integration user, the account Rejoin works as: user license "Salesforce Integration", profile "Minimum Access - API Only Integrations". Assign it the permission set license "Salesforce API Integration" and the permission set "Rejoin Integration".
5. In Setup, create an External Client App (Salesforce's registration for a program that logs in):
   - enable OAuth with the scope "Manage user data via APIs (api)" and any callback URL,
   - enable the client credentials flow (the app logs in with its own key and secret),
   - in the app's policies, set "Run As" to the integration user.
6. Copy the consumer key and secret of the app, and your org's My Domain URL, into `~/.config/rejoin/token.curl`. Replace the three placeholders, keep the quotes, and run `chmod 600` on the file.

```ini
url = "https://YOUR-DOMAIN.my.salesforce.com/services/oauth2/token"
data-urlencode = "grant_type=client_credentials"
data-urlencode = "client_id=YOUR_CONSUMER_KEY"
data-urlencode = "client_secret=YOUR_CONSUMER_SECRET"
```

To check the login, this must print `true`: `curl -sK ~/.config/rejoin/token.curl | jq 'has("access_token")'`

### Start

`scripts/setup-secrets` reads that file and writes `.env` (a generated SQL Server password) and `dotnet/Rejoin/.env` (the service's settings). Git ignores both.

```bash
scripts/setup-secrets
docker compose --profile app up -d --build --wait    # SQL Server and the service
```

The status page is on <http://localhost:5080>. The first start creates the database and copies all records.

For development, run only SQL Server in Docker and the service with `dotnet run`:

```bash
docker compose up -d --wait
cd dotnet && dotnet run --project Rejoin
```

Never run both at once: two copies of Rejoin would read and send the same changes.

## The demo

Run from the repository root, with the service started by Docker. The seed script creates 250 fictional members named `Sample-001` to `Sample-250`, each with one certification. The scripts change only these records.

```bash
scripts/seed-salesforce
```

On a new org that is 500 new records, which take about 100 seconds to arrive. Then both sides must match:

```bash
docker compose --profile app exec app dotnet Rejoin.dll compare
```

Kill the service, change 500 records in Salesforce and 20 in SQL Server:

```bash
docker compose --profile app kill app
scripts/change-salesforce
docker compose exec -T db bash -c 'SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" /opt/mssql-tools18/bin/sqlcmd -C -b -S localhost -U sa -d Rejoin' <<'SQL'
UPDATE TOP (20) c
SET Status = CASE WHEN c.Status = 'Active' THEN 'Expired' ELSE 'Active' END,
    CreditHours = ISNULL(c.CreditHours, 0) % 100 + 1
FROM dbo.Certifications AS c
JOIN dbo.Members AS m ON m.SalesforceId = c.MemberId
WHERE m.LastName LIKE 'Sample-%' AND c.IsDeleted = 0;
GO
SQL
```

Start it again, give it a minute, and compare:

```bash
docker compose --profile app up -d --wait
sleep 60
docker compose --profile app exec app dotnet Rejoin.dll compare
```

`change-salesforce` also deletes 10 certifications. If your SQL update hit one of them, the status page shows that update as failed, because there is no record left to send it to. This is expected.

## Commands

- `compare` reads both sides, changes nothing and prints what is missing, extra, duplicated, different or still waiting to be sent, by field name and by certification number or, for a member, Salesforce ID. It exits with 0 when they match, 1 when they differ and 2 when a side cannot be read.
- `retry-failed` queues failed updates again. Temporary errors are retried automatically. An update that Salesforce rejects is marked as failed and listed on the status page: fix the cause, then run this.

With Docker: `docker compose --profile app exec app dotnet Rejoin.dll retry-failed`. In development, from `dotnet/`: `dotnet run --project Rejoin -- retry-failed`.

### Change the database

The database comes first: numbered SQL scripts in [`database/`](database) define it, and [DbUp](https://dbup.readthedocs.io), a script runner, applies the new ones when the service starts.

1. Add the next numbered script, such as `database/003_add_column.sql`. Never edit a script that has already run.
2. Start the service once.
3. Run `scripts/scaffold`, which generates the C# classes in `dotnet/Rejoin/Data/Entities/` from the database. A new table also needs a `--table` line in that script.

## Run it in Azure

For demos, the service runs in Azure Container Apps and the data in the free tier of Azure SQL Database. [`azure/main.bicep`](azure/main.bicep) creates both. The service runs as exactly one replica, and the status page and the database are opened to your IP address (the database also to Azure services).

You need an Azure subscription, the Azure CLI, the GitHub CLI and your own GitHub copy of this repository.

1. `az login` and `gh auth login`.
2. Create a classic GitHub token with only `read:packages`. Azure uses it to download the image.
3. Run `scripts/setup-secrets`, then `azure/setup`. It asks for your IP address and the token, creates the identity that GitHub Actions uses, and stores the GitHub secrets.
4. In GitHub, run the workflow `azure` with `deploy`. The first time takes about 16 minutes and leaves the service running. Later, use `stop` and `start`. The database pauses after 15 idle minutes; a start then took about 90 seconds instead of 30. If your IP address changes, run `azure/setup` again, then `deploy`.

The service starts with an empty database, so it first copies everything from Salesforce. The free amounts are about 200 running hours of the container app and 100,000 vCore seconds of the database a month. The database pauses when its amount is used up. The container app is billed when you leave it running beyond its amount, so stop it after the demo.

Never run it next to a local copy: both would send their changes to the same Salesforce org.

## Tests

```bash
cd dotnet && dotnet test
```

- The database tests run against a real SQL Server in Docker (Testcontainers).
- Salesforce is faked, both the REST API and the Pub/Sub API. The tests never contact an org.
- Gap events (Salesforce reports a change without its details) and overflow events (too many changes to list) cannot be caused on request, so the tests make them artificially.
- GitHub Actions runs all tests on Linux, and the build and the tests without a database on Windows.
- The Apex tests run in your org: `sf apex run test -o rejoin --wait 10`

## Known limits

- Run one copy of the service at a time.
- Each event is saved on its own, so half of a large Salesforce transaction can be visible for a moment.
- An incoming event that cannot be read or saved holds up all later changes from Salesforce, because skipping it would lose a change. The status page shows the reason.
- A full copy holds all records in memory, and is followed by a replay of up to 72 hours of events.
- Many new records at once are slow, because each one is fetched separately (500 took about 100 seconds).
- The status page has no login. It is meant for localhost, or in Azure for one IP address.
- Recovery from an expired replay ID was tested with a damaged one. A real stop of more than 72 hours has not been done yet.
- Records are only created in Salesforce.
- A certification that is deleted and created again gets a new status.
- Database scripts run when the service starts. A company would often make that a separate deployment step.

## How AI was used

The author wrote the Apex class, the trigger and the Apex tests by hand, except the 200-record test and the checks of the saved values in three tests, which Claude wrote. Claude Code wrote the .NET code, the SQL scripts, the shell scripts, the Docker, Bicep and GitHub Actions files and this README, following the plan and the decisions of the author (two-way sync with one owner per field, database first with SQL scripts, folder layout).

## License

[MIT](LICENSE)
