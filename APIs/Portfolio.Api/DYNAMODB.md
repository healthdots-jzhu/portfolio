# Moving portfolio storage to DynamoDB

PostgreSQL remains required for Users and sign-in. OwnerId and CreatedBy still refer to PostgreSQL user IDs. S3 keys and file contents are unchanged. Keep the PostgreSQL user records for as long as their portfolios or history exist. There are no cross-database foreign keys.

## One-time cutover per environment

The API always uses DynamoDB for portfolio data. There is no runtime provider setting. Old PORTFOLIO_STORAGE_MODE and PortfolioStorage__Mode values have no effect. Startup checks the STORE marker and stops if the import is incomplete. It does not read, compare or copy the PostgreSQL portfolio tables on restart.

### GitHub Actions

For an existing PostgreSQL deployment, open **Actions → One-time deployment and PostgreSQL to DynamoDB migration → Run workflow**. Select the release branch and environment. Run beta first, then staging and prod independently.

Before confirming, take a PostgreSQL backup, pause any writers outside ECS and allow for API downtime. Check that RDS is running and the scheduled stop at 00:00 UTC falls outside the window. The workflow uses the same GitHub environments, OIDC roles, secrets and Terraform state as workflows 1, 2 and 3. It expects a stable API on the current ECR latest image, with its ECS scaling target configured.

Type the environment name to confirm. Terraform provisions the data table and removes the old cache. The backend build publishes a commit tag without moving latest. The migration job suspends scaling, drains the service, runs both commands below with the candidate image digest and checks the task exit codes and readiness marker. It then promotes the image, restores capacity and checks the running digest before frontend deployment. Subsequent releases use the regular workflows.

**Recovery**

- A failed import with no marker and a confirmed stopped task restores the previous API when latest is unchanged. Check for partial imports before retrying. If PostgreSQL changed, reconcile any conflicting destination rows first.
- If verification fails, a task's state is unknown or promotion fails, inspect the migration job and ECS logs under `/ecs/{project}-{environment}`. Check running tasks, the STORE marker and ECR latest before enabling writes. The job logs the original desired count, digest and scaling settings for recovery. A cancelled runner can also leave the service drained. Restore scaling after resolving the failure.
- If only frontend deployment fails, rerun workflow 3. Do not repeat the import. The workflow rejects destinations with an existing marker.

### Manual alternative

1. Provision the portfolio data table with Terraform. Check the portfolio_data_table output and the ECS task definition. Keep the old API image available until the new image has completed the offline import. Use a dedicated data table with point-in-time recovery and no TTL.
2. Back up PostgreSQL. Stop legacy portfolio writers, including scripts and old API tasks. Keep writes paused until the new deployment is ready. Confirm the source, destination, AWS account, region and endpoint. PortfolioStorage:ServiceUrl overrides the DynamoDB endpoint for local development.
3. Run a standalone ECS task with the new API image, its usual connection secret and task role, and the command override ["--migrate-portfolios"]. The import verifies the copied records before writing the readiness marker. A separate ["--verify-portfolios"] task can repeat the comparison while writes remain paused. Check exit codes and logs. Neither command starts an HTTP listener.
4. Deploy the new API service. Check owner lists, editor, assets, version history and public locales. Public content may be cached. Resume writes only after the old tasks have stopped. Future deployments start the API normally.
5. Before any new DynamoDB writes, rollback requires redeploying the previous PostgreSQL-backed image. After writes, freeze traffic and reconcile changes before reverting. There is no dual write or reverse import.

The importer only inserts missing records. It rejects conflicts, extra items and inconsistent counters. Resume an interrupted import against an unchanged source. Do not repeat the import or verification after accepting new writes. Neither command deletes PostgreSQL rows.

## Local rehearsal

With Docker Compose, start postgres and dynamodb-local, seed the PostgreSQL schema and records, and create the table using the local endpoint with dummy AWS credentials. Keep the same DynamoDB Local container throughout the rehearsal. Its filesystem is disposable.

```powershell
docker compose stop api
docker compose up -d postgres dynamodb-local
# Only for a missing data table
aws dynamodb create-table --endpoint-url http://localhost:8000 --region ca-central-1 --table-name portfolio-dev-data --attribute-definitions AttributeName=PK,AttributeType=S AttributeName=SK,AttributeType=S --key-schema AttributeName=PK,KeyType=HASH AttributeName=SK,KeyType=RANGE --billing-mode PAY_PER_REQUEST
docker compose build api
docker compose run --rm api --migrate-portfolios
# After a successful import, start the API normally on every deployment
docker compose up -d api
```

For an already migrated environment, skip the import and use only `docker compose up -d --build api`. Use `docker compose stop` to retain the current DynamoDB Local container. Removing the container loses its local contents. For AWS, Terraform supplies the data table name. For direct development runs the Development profile targets healthdots-portfolio-dev-data in AWS. Use the Docker profile inside Compose for the local endpoint.

## Inspect a single record

From PowerShell at the repository root, use the .NET 10 SDK and the read-only inspector. Replace the example IDs and profile. The first run restores the AWS SDK package.

```powershell
.\scripts\Show-Portfolio.ps1 EU2OPK -Language en
.\scripts\Show-Portfolio.ps1 -PersonId jason -Version 2
.\scripts\Show-Portfolio.ps1 EU2OPK -SortKey 'A#images/photo.jpg'
.\scripts\Show-Portfolio.ps1 EU2OPK -Language en -Environment Beta -Profile my-profile
.\scripts\Show-Portfolio.ps1 -Clipboard
.\scripts\Show-Portfolio.ps1 -Path .\record.json
```

Without a selector the lookup returns portfolio metadata. Local uses 127.0.0.1:8000. Development, Beta, Staging and Prod use the AWS region and data table from the matching API settings and require dynamodb:GetItem. Omitting the profile on AWS uses the SDK credential chain. The inspector issues one GetItem per record, plus a lookup when using PersonId. Clipboard and file inputs work offline with a full JSON record or indexed Payload object. Output includes decompressed content, so keep it out of shared logs.

## Storage layout and limits

Each P#id partition holds META, L#language, A#assetKey and V#zero-padded-version-number rows. PERSON, DOMAIN, OWNER and VERSION lookup rows support natural keys, owner lists and integer version routes. SEQ counters start at the highest imported IDs. Conditional transactions protect revisions and unique keys. Counters can have gaps after failed writes.

The importer holds the compressed source in memory and scans the destination. Size the migration task accordingly. A single compressed record over 395 KiB fails before import. Runtime writes must fit one DynamoDB transaction (100 items and 4 MiB including lookup rows). Version lists currently read the full snapshots for the portfolio. Test large histories and publish operations in staging before production.
