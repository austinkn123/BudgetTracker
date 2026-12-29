# Deploying BudgetTracker to AWS Lambda (personal account)

One Lambda function serves both the API (`/api/*`) and the React SPA (`wwwroot`) behind a public Function URL.
The database is Neon Postgres. Everything runs in **us-east-2**. Optionally, a free Cloudflare Worker serves the SPA
and forwards the API to the function (step 6).

After the first setup, deploys don't need your PC: see [Deploying from GitHub](#deploying-from-github).

| Piece | Choice | Why |
|---|---|---|
| Runtime | `provided.al2023`, arm64, self-contained .NET 10, executable named `bootstrap` | Chosen when Lambda had no managed .NET 9 runtime. A self-contained runtime is patched only by rebuilding and redeploying, so do that after each .NET patch release. |
| Front door | Lambda Function URL, `AuthType: NONE` | Auth happens in the app: Cognito JWT on `/api`, Plaid-signed JWT on the webhook. |
| Secrets | SSM Parameter Store under `/budgettracker`, read at cold start | CloudFormation can't put `ssm-secure` (SecureString) values into Lambda environment variables. |
| Background sync | Disabled on Lambda | The client calls `POST /api/plaid/sync?staleAfterHours=N` instead of the hosted sweep. |
| Data Protection keys | SSM SecureStrings under `/budgettracker-dataprotection` | Every instance shares one key ring, so encrypted Plaid and Webull tokens survive cold starts. See [Data Protection keys](#data-protection-keys). |

## Prerequisites

- AWS CLI v2, configured for your account (`aws configure`)
- AWS SAM CLI (a recent version — it creates both Function URL permissions Lambda now requires)
- .NET 10 SDK, `dotnet-ef`, and Amazon.Lambda.Tools: `dotnet tool install -g Amazon.Lambda.Tools`
- Node/npm. Packaging runs the client's `npm run build` through the `.esproj`, so the client must compile.
- A Neon project. Use the **direct** (non-pooler) connection string.
- The client's Cognito settings, which are baked in at build time. See step 3.
- On Windows, run the commands below in Git Bash or WSL. They're bash; `deploy/*.ps1` are the only PowerShell scripts.

## 1. Store configuration in SSM

Parameter names map to .NET configuration keys: `/budgettracker/Plaid/Secret` becomes `Plaid:Secret`.
Use `SecureString` for secrets. The app loads everything under the path, decrypting as it goes.

```bash
REGION=us-east-2

aws ssm put-parameter --region $REGION --type SecureString --overwrite \
  --name /budgettracker/ConnectionStrings/BudgetTrackerConnection \
  --value "Host=<neon-host>;Database=<db>;Username=<user>;Password=<password>;SSL Mode=VerifyFull"

aws ssm put-parameter --region $REGION --type SecureString --overwrite \
  --name /budgettracker/Plaid/ClientId --value "<plaid-client-id>"

aws ssm put-parameter --region $REGION --type SecureString --overwrite \
  --name /budgettracker/Plaid/Secret --value "<plaid-secret>"

aws ssm put-parameter --region $REGION --type String --overwrite \
  --name /budgettracker/Plaid/Environment --value "sandbox"          # or "production"

aws ssm put-parameter --region $REGION --type String --overwrite \
  --name /budgettracker/Plaid/BaseUrl --value "https://sandbox.plaid.com"   # or https://production.plaid.com
```

Webull (optional). The Investments page and the scheduled close snapshot need the OpenAPI app key and secret. Without
them, no Webull card renders. `BaseUrl` defaults to the sandbox, so for a real account set it to production:

```bash
aws ssm put-parameter --region $REGION --type SecureString --overwrite \
  --name /budgettracker/Webull/AppKey --value "<webull-app-key>"

aws ssm put-parameter --region $REGION --type SecureString --overwrite \
  --name /budgettracker/Webull/AppSecret --value "<webull-app-secret>"

aws ssm put-parameter --region $REGION --type String --overwrite \
  --name /budgettracker/Webull/BaseUrl --value "https://api.webull.com"
```

After the next cold start, open Settings → Webull in the app and tap **Verify in Webull app**. Production then asks you
to approve in the Webull app or by SMS.

Cognito settings (`Region`, `UserPoolId`, `ClientId`, `Authority`) are not secret and already ship in
`appsettings.json`. To override them without a rebuild, add parameters under `/budgettracker/Cognito/...`,
for example:

```bash
aws ssm put-parameter --region $REGION --type String --overwrite \
  --name /budgettracker/Cognito/ClientId --value "<app-client-id>"
```

Don't create `/budgettracker/Plaid/WebhookUrl` or `/budgettracker/Plaid/RedirectUri` yet. Neither URL exists until step 5.

## 2. Create the schema in Neon

Run this from the repo root. It applies every migration in `BudgetTracker.Domain/Migrations`, including the
`DataProtectionKeys` table. Run it again before each deploy that adds a migration: the Lambda never migrates on its own.

```bash
dotnet ef database update \
  --project BudgetTracker.Domain --startup-project BudgetTracker.Server \
  --connection "Host=<neon-host>;Database=<db>;Username=<user>;Password=<password>;SSL Mode=VerifyFull"
```

## 3. Build the Lambda package

**First, the client's Cognito settings.** Vite bakes them into the JavaScript at build time, and
`src/auth/amplifyConfig.ts` throws at startup without them: the deployed site would be a blank page with
`Missing required Cognito environment variables` in the browser console. Create
`budgettracker.client/.env.production.local` (Vite reads it for production builds only; `*.local` is gitignored) with
the values from the `Cognito` section of `BudgetTracker.Server/appsettings.json`:

```bash
VITE_COGNITO_REGION=<Cognito:Region>
VITE_COGNITO_USER_POOL_ID=<Cognito:UserPoolId>
VITE_COGNITO_USER_POOL_CLIENT_ID=<Cognito:ClientId>
```

These aren't secrets: they end up in the public JavaScript bundle either way. If you change the pool or app client,
update both this file and `appsettings.json` (or its SSM override), then rebuild.

```bash
cd BudgetTracker.Server
dotnet lambda package -c Release -f net10.0 --function-architecture arm64 \
  --msbuild-parameters "--self-contained true -p:LambdaCustomRuntime=true -p:DebugType=None" \
  --output-package ../deploy/artifacts/budgettracker.zip
cd ..
```

- `-p:LambdaCustomRuntime=true` renames the executable to `bootstrap` and turns on invariant globalization,
  because the AL2023 base has no ICU. See `BudgetTracker.Server.csproj`.
- `dotnet lambda package` keeps the Unix execute bit on `bootstrap` even when you build on Windows.
  A plain `Compress-Archive` of `dotnet publish` output would drop it, and the function wouldn't start.
- The zip is about 50 MB, which is over the direct-upload limit. `sam deploy` uploads it through S3 (`resolve_s3 = true`).

`sam build` is intentionally not used. The template's `CodeUri` points at this prebuilt zip.

## 4. Deploy

```bash
cd deploy
sam deploy --guided      # first time; accept the samconfig.toml defaults (stack "budgettracker", us-east-2)
# later: sam deploy
```

The stack output `FunctionUrl` is the app's public address, for example `https://abc123.lambda-url.us-east-2.on.aws/`.

## 5. After the first deploy

1. **Plaid webhook and OAuth redirect.** Point Plaid at the function, then deploy again or wait for the next cold
   start. SSM is read once per cold start. `<FunctionUrl>` already ends in `/`:

   ```bash
   aws ssm put-parameter --region us-east-2 --type String --overwrite \
     --name /budgettracker/Plaid/WebhookUrl --value "<FunctionUrl>api/plaid/webhook"
   aws ssm put-parameter --region us-east-2 --type String --overwrite \
     --name /budgettracker/Plaid/RedirectUri --value "<FunctionUrl>plaid-oauth"
   aws lambda update-function-configuration --region us-east-2 --function-name budgettracker \
     --description "plaid urls set $(date +%s)"   # forces fresh instances
   ```

   New links register the webhook automatically. Links made before this point don't: without the hosted sweep,
   nothing calls `/item/webhook/update` for them on Lambda, so relink those banks (or rely on `/sync`).

   If `RedirectUri` is empty or unset, `redirect_uri` is left out of link tokens. OAuth banks (Chase, BofA) still
   work on desktop through a popup. The redirect is the fallback for phones and in-app browsers that block popups.
2. **Cognito.** If the client uses the Hosted UI or OAuth redirects, add the Function URL to the app client's
   callback and sign-out URLs. Direct SRP sign-in from the SPA needs no change.
3. **Plaid dashboard.** Add `<FunctionUrl>plaid-oauth`, exactly as set in SSM, to Allowed redirect URIs. It must be
   HTTPS with no `#`. To test locally on sandbox, also add `https://localhost:53608/plaid-oauth` and set
   `Plaid:RedirectUri` to it in `BudgetTracker.Server/appsettings.Local.json`.
4. **Smoke test.** Open `<FunctionUrl>`, sign in, link a sandbox bank (`user_good` / `pass_good`), then refresh.

## 6. Cloudflare front door (optional, free)

A Worker on Cloudflare's free plan serves the SPA from Cloudflare's edge and forwards `/api/*` and `/health*` to the
Function URL. Pages load without waiting on a Lambda cold start, and the app gets a stable address
(`https://budgettracker.<your-subdomain>.workers.dev`, or your own domain). The Lambda still runs the API, so steps
1–4 don't change. Only the URLs you give Plaid in step 5 do. Config: `deploy/cloudflare/`.

The free plan meters only forwarded requests (100,000 a day). Static files are free and unmetered. The .NET API
can't run on Workers itself. Cloudflare Containers could run it, but they need the $5/month Workers Paid plan.

Do this after step 4, so the Function URL exists, and with `.env.production.local` from step 3 in place:

```bash
cd budgettracker.client && npm ci && npm run build && cd ..   # writes budgettracker.client/dist
cd deploy/cloudflare
npx wrangler login                     # once; opens the browser
npx wrangler deploy                    # prints the Worker URL
npx wrangler secret put API_ORIGIN     # paste the FunctionUrl from step 4; this redeploys the Worker
```

**Lock the Function URL to the Worker.** The Worker sends a shared secret in `X-Origin-Auth`, and the Lambda answers
403 to any request without it (`CloudflareOriginGuard.cs`), so nobody can skip Cloudflare by calling the Function URL.
Generate the secret once and store it in both places without printing it (Git Bash):

```bash
secret=$(openssl rand -hex 32)
printf %s "$secret" | npx wrangler secret put ORIGIN_SECRET    # from deploy/cloudflare
MSYS_NO_PATHCONV=1 aws ssm put-parameter --region us-east-2 --type SecureString --overwrite \
  --name /budgettracker/Cloudflare/OriginSecret --value "$secret" >/dev/null
unset secret
```

The Worker also caps each client IP at 300 forwarded requests a minute (`API_LIMITER` in `wrangler.jsonc`) and answers
the rest with 429, so a flood through Cloudflare never reaches the Lambda. It needs Wrangler 4.36 or later. If
`wrangler deploy` rejects the `ratelimits` block on your plan, delete the block: `worker.js` skips the check without it.
Requests sent straight to the Function URL still each cost an invocation (and get a 403). To cap that too, pass
`ReservedConcurrency` (for example 10) to `sam deploy`. AWS rejects it on accounts whose concurrency limit is 10.

Order matters: deploy the Worker first (an extra header is harmless), then `sam deploy` or restart the Lambda so it
rereads SSM and starts enforcing. To rotate, repeat all of it. Requests fail with 403 between the two steps.
Without the SSM parameter (local dev, tests) the check is off.

Then:

1. **Plaid.** In step 5, use the Worker URL in place of `<FunctionUrl>`. It has no trailing slash, so add one:
   `WebhookUrl` = `<WorkerUrl>/api/plaid/webhook`, `RedirectUri` = `<WorkerUrl>/plaid-oauth`. Put the same redirect
   URI in the Plaid dashboard's Allowed redirect URIs.
2. **Smoke test.** `curl <WorkerUrl>/health` returns 200 and `curl -i <FunctionUrl>health` returns 403. Open
   `<WorkerUrl>`, sign in, and link a sandbox bank.
   `npx wrangler tail` shows forwarded requests live.
3. **Shipping client changes.** Rebuild the client and run `npx wrangler deploy`. The Lambda zip still carries its
   own copy of the SPA at the Function URL, so repackage it too, or that copy goes stale.
   Browser security headers (CSP, HSTS, frame and referrer policies) come from `budgettracker.client/public/_headers`,
   which Vite copies into `dist`. A new third-party origin (script, API, iframe) must be added to its CSP, or the
   browser blocks it: check the console for CSP errors after a change.
4. **Own domain (optional).** If the domain's DNS is on Cloudflare, add
   `"routes": [{ "pattern": "budget.example.com", "custom_domain": true }]` to `wrangler.jsonc` and deploy again.
   Cloudflare creates the DNS record and certificate. Use that hostname for the Plaid URLs.

## Deploying from GitHub

The `Deploy` workflow (`.github/workflows/deploy.yml`) ships `main` without your PC. Start it from **Actions > Deploy >
Run workflow**. It builds, then waits for you. Open the run on your phone, read what would ship, then tap **Review
deployments**, tick `production` and approve. Reject a run you don't want: the next one may queue behind it.

Once approved, it does steps 2 to 4 and the Worker part of step 6, in this order:

1. AWS lists what would change. If anything is outside the role's reach, it stops here with nothing changed.
2. Pending migrations run on Neon.
3. The Lambda updates. If that fails, CloudFormation puts the previous version back.
4. The Worker and the client deploy.
5. It checks that the live page is this build, and that the API answers and reaches the database.

It refuses to start if CI hasn't passed on that commit, or if the `production` environment has no reviewer. It also
refuses to put an older commit over a newer one, so to undo a change, revert it on `main` and deploy that.

**What GitHub can do in prod.** No AWS key is stored. AWS trusts only a job in this repo's `production` environment, and
only for an hour at a time. The role (`deploy/github-deploy-role.yaml`) can update the two functions, their alarms, metric
filters and saved queries, and read the database connection string. It can't touch IAM roles, function URLs, schedules or
alert emails. Deploy a change to those from your PC with step 4, or from AWS CloudShell. The Cloudflare token can only
deploy this one Worker. Approved code still runs in the Lambda, which reads every `/budgettracker` secret, so the approval
is the real guard.

**Keep the repo public, or upgrade first.** On GitHub's free plan, environments only have reviewers in public repos. If
the repo goes private, the workflow refuses to run. Delete the `budgettracker-github-deploy` stack in that case, because
AWS can't see that the approval is gone.

### Setup (once)

Do these in order: the approval has to exist before anything trusts it.

1. **GitHub approval.** Repo **Settings > Environments > New environment**, named `production`:
   - **Required reviewers:** on, with yourself. Leave **Prevent self-review** off, or you can't approve runs you start.
   - **Allow administrators to bypass configured protection rules:** off.
   - **Deployment branches and tags:** Selected branches and tags, with one rule for the branch `main`.
2. **AWS role.** Open CloudShell in the AWS console (us-east-2) and paste this. It prints the role's ARN.

   ```bash
   curl -fsSO https://raw.githubusercontent.com/austinkn123/BudgetTracker/main/deploy/github-deploy-role.yaml
   aws iam list-open-id-connect-providers --output text   # if this shows token.actions.githubusercontent.com,
                                                          # add to the next line: --parameter-overrides CreateOidcProvider=false
   aws cloudformation deploy --region us-east-2 --stack-name budgettracker-github-deploy \
     --template-file github-deploy-role.yaml --capabilities CAPABILITY_NAMED_IAM
   aws cloudformation describe-stacks --region us-east-2 --stack-name budgettracker-github-deploy \
     --query "Stacks[0].Outputs[0].OutputValue" --output text
   ```

   To change the role later, run the `curl` and `aws cloudformation deploy` lines again, without the override.
3. **Cloudflare token.** In the Cloudflare dashboard, **Manage Account > Account API Tokens > Create Token**. Scope it to
   **Specified Workers**, choose `budgettracker`, and give it the **Editor** role. The token is shown once.
4. **GitHub secrets.** On the `production` environment's page, under **Environment secrets**, add these four. Use that
   page and not the repository's own secrets, which any workflow can read without an approval.

   | Name | Value |
   |---|---|
   | `AWS_DEPLOY_ROLE_ARN` | The ARN from step 2 |
   | `CLOUDFLARE_API_TOKEN` | The token from step 3 |
   | `CLOUDFLARE_ACCOUNT_ID` | The ID after `dash.cloudflare.com/` in the dashboard's address |
   | `APP_URL` | The site's address, such as `https://budgettracker.<your-subdomain>.workers.dev` |

## Sign-up

Self sign-up is on for pool `us-east-2_SNf5BlMBR` (since 2026-11-28; it was off from 2026-10-10). Anyone can create
an account at `/signup`, confirm it with the code Cognito emails, and link banks billed to your Plaid account, within
the limits below. Cognito's
default email sender allows about 50 emails a day. Turn it off again with the script below; the `/signup` page then
fails at Cognito with "SignUp is not permitted for this user pool".

```powershell
./deploy/cognito-signup.ps1           # disable: admin-created users only
./deploy/cognito-signup.ps1 -Enable   # re-enable
```

`UpdateUserPool` resets every field you omit to its default, so the script backs the pool JSON up to `$env:TEMP`
first and sends every setting back unchanged except `AllowAdminCreateUserOnly`. Use a current AWS CLI v2. An older
one (2.18.10, for example) can't see newer fields such as `UserPoolTier` or `IssuerConfiguration`, so it can't send
them back. Console alternative: Cognito → user pool → Sign-up → Self-service sign-up.

The sign-up flow lives in `budgettracker.client/src/pages/SignUpPage.tsx` (details, then the emailed code, then
straight into the app). Signing in to an account that was never confirmed sends a new code and opens that page.

### Limits

Strangers can sign up, so three limits keep the bill fixed. All three are SSM values read at cold start. Change one,
then force fresh instances:

| Limit | SSM parameter | Default | What happens at the limit |
| --- | --- | --- | --- |
| App users | `/budgettracker/SignUp/MaxUsers` | 50 | `/signup` shows "Sign-ups are closed". An account created anyway (old tab, direct Cognito call) gets no profile: every API call answers 403 and the app signs it out to `/signup`. |
| Banks per user | `/budgettracker/Plaid/MaxBanksPerUser` | 2 | Linking another bank fails before Plaid is called (409). Reconnecting an existing bank still works. |
| Webull | `/budgettracker/Webull/OwnerUserId` | unset | The key is your own Webull OpenAPI key, so only this `Users.Id` can use it. Everyone else (and everyone, while unset) sees Webull as not set up. |

Worst case is MaxUsers � MaxBanksPerUser linked banks (100). Existing users and banks are never cut off.

```bash
aws ssm put-parameter --region us-east-2 --type String --overwrite   --name /budgettracker/SignUp/MaxUsers --value "50"
aws lambda update-function-configuration --region us-east-2 --function-name budgettracker   --description "limits changed $(date +%s)"   # forces fresh instances
```

Set `MaxUsers` to `0` to stop new accounts at once without touching Cognito, or turn self sign-up off with the
script above. Neither stops billing for banks already linked; those charge until they are disconnected.

## Going live (sandbox → real banks)

1. **Plaid plan.** In the Plaid Dashboard, confirm Trial eligibility (teams created on or after 2026-04-15): 10 free
   production Items, and removing an Item doesn't free its slot. Otherwise apply for Pay-as-you-go.
2. **App profile.** Fill in Application display information and Company information. Some banks reject apps with
   empty profiles. On Trial the security questionnaire isn't required, Chase included.
3. **Production secret.** Copy it from the dashboard. It differs from the sandbox secret.
4. **Switch environment.** Set these in SSM and force fresh instances (step 5). To link from your machine instead,
   set the same `Plaid` keys in `BudgetTracker.Server/appsettings.Local.json`.

   ```bash
   aws ssm put-parameter --region us-east-2 --type String --overwrite \
     --name /budgettracker/Plaid/Environment --value "production"
   aws ssm put-parameter --region us-east-2 --type String --overwrite \
     --name /budgettracker/Plaid/BaseUrl --value "https://production.plaid.com"
   aws ssm put-parameter --region us-east-2 --type SecureString --overwrite \
     --name /budgettracker/Plaid/Secret --value "<production-secret>"
   ```
5. **Relink.** Sandbox Items don't carry over.

## Reconnecting a bank

When a bank needs a new sign-in (`ITEM_LOGIN_REQUIRED` on sync, or a `PENDING_DISCONNECT` / `PENDING_EXPIRATION`
webhook), its card in Settings shows "Needs sign-in" with a **Reconnect** button, and the dashboard shows a warning.
Reconnect uses Plaid update mode, which keeps the same Item, so no new Trial slot is used. Unlinking and relinking
would use one. In Development, `POST /api/plaid/sandbox/connections/{plaidItemId}/reset-login` forces the state on a
sandbox Item for testing; the next sync flags it.

## Checking on the app

- **Is it up?** `GET <FunctionUrl>health` returns 200 without sign-in and never touches the database.
- **Can it reach the database?** `GET <FunctionUrl>health/ready` with a signed-in user's token returns 200, or 503 if
  the database does not answer. Call it by hand only: polling it would keep Neon from scaling to zero.
- **Logs:** CloudWatch Logs Insights > Saved queries > `BudgetTracker/` has seven queries that deploy with the stack:
  find a request by correlation ID, warnings and errors, unhandled exceptions, security events, slow database
  commands, and Plaid and Webull sync outcomes. The correlation ID is in the browser
  console line for a failed request and in the `correlationId` field of an error response.
- **Traces:** X-Ray tracing is on (`Tracing: Active`). Each log line carries the trace as `XRayTraceId`. X-Ray bills
  per trace recorded beyond its free tier.

The deploying identity needs `logs:PutQueryDefinition` for the saved queries.

### Scheduled Webull snapshot

A second function, `budgettracker-webull-close-snapshot`, runs from the same package on an EventBridge Scheduler
schedule: weekdays at 4:45, 5:45 and 6:45 pm New York time. It saves each Webull-connected user's daily portfolio value
once a day, after the 4:30 pm close; the later runs only act if an earlier one failed. It has no URL and its own
`budgettracker-webull-close-snapshot-errors` alarm.

### Email alerts

Two alarms email you: when the Lambda crashes or times out, and when a request fails with an unhandled exception
(HTTP 500). Each emails again when it recovers. An optional monthly cost budget emails at 80% of actual and 100% of
forecast spend. The budget covers the whole AWS account, not just this stack.

Pass the address and budget on the command line. `parameter_overrides` replaces the whole list, so repeat the
existing two:

```bash
sam deploy --parameter-overrides \
  SsmParameterPath=/budgettracker AspNetCoreEnvironment=Production \
  AlertEmail=you@example.com MonthlyBudgetUsd=10
```

Don't add them with `sam deploy --guided`: it saves its answers to `samconfig.toml`, which is committed.

After the deploy, AWS emails a confirmation link. Nothing is sent until you click it. With `AlertEmail` empty (the
default) the alarms still exist in CloudWatch but email nobody, and with `MonthlyBudgetUsd` 0 no budget is created.

## Data Protection keys

The Data Protection key ring encrypts the stored Plaid and Webull access tokens. Lose a key and every token it
encrypted is gone: those banks must be relinked, and on Plaid's Trial each relink uses one of the 10 production Items.

On Lambda the ring lives in SSM under `/budgettracker-dataprotection` (stack parameter `DataProtectionSsmPath`): one
SecureString per key, named `key-<id>`, encrypted with the AWS-managed `aws/ssm` key. Standard parameters and that
key cost nothing at this volume. The path sits outside `/budgettracker` on purpose, so the keys never load into app
configuration. The app makes a new key every 90 days and never deletes one. Don't change the path once keys exist
there. Locally (no `DataProtection:SsmPath`), keys stay in the database.

### Moving the keys out of the database

The ring used to live in the `DataProtectionKeys` table, unencrypted. It moves in stages, one deploy each, and every
stage can be rolled back to the one before it.

**Stage 1 (deployed 2026-12-01): SSM first, database as fallback.** Each load of the ring copied any key SSM lacked
into SSM, and new keys went to both stores.

**Stage 2a (current code): SSM alone.** On Lambda nothing reads or writes the table any more. It stays in place until
stage 2b.

1. Before the deploy, compare names, without decrypting anything. SSM:

   ```bash
   MSYS_NO_PATHCONV=1 aws ssm get-parameters-by-path --region us-east-2 \
     --path /budgettracker-dataprotection --query "Parameters[].Name" --output text
   ```

   Neon: `SELECT "FriendlyName" FROM "DataProtectionKeys" ORDER BY 1;`. Every name in the table must be in SSM. If one
   is missing, don't deploy: tokens encrypted with it could no longer be decrypted.
2. Deploy as usual with all stack parameters. This stage adds no migration.
3. Sign in, open Settings and tap **Refresh all** under linked accounts. That decrypts every Plaid token.
4. Check that it worked: the "Plaid sync outcomes" saved query shows `Completed` syncs, and `filter EventId = 2009`
   (a token that can't be decrypted) finds nothing since the deploy.

To roll back, redeploy the last stage 1 build (`db8fe5d`), not anything older than stage 1: keys minted after stage 2a exist
only in SSM.

**Stage 2b (later): drop the table.** After stage 2a has run clean for about a week, an EF migration drops
`DataProtectionKeys`, `BudgetTrackerDbContext` stops implementing `IDataProtectionKeyContext`, and local dev keeps its
keys on disk instead, so local sandbox banks are relinked once. Before applying it to Neon, create a Neon branch so
the table can be restored.

## Notes and caveats

- **Until stage 2b, the database still holds the keys made before stage 2a in plain text**, and today's tokens are
  encrypted with them. Anyone with database read access can therefore still decrypt the access tokens. A Plaid token
  alone can't call Plaid, though: every request also needs the `client_id` and `secret`, which live in SSM, not the
  database. Still treat the Neon credentials as sensitive.
- `ASPNETCORE_ENVIRONMENT` is `Production`, so the `/api/plaid/sandbox/*` routes and the OpenAPI document return 404.
- `now()` column defaults use the database session time zone. Neon defaults to UTC. Application-written
  timestamps are always `DateTime.UtcNow`.
- Cold start costs one `GetParametersByPath` call and the EF model build. If that hurts, raise memory, since CPU
  scales with it.
- Rotating a secret: update the SSM parameter, then force new instances (any configuration update does it).
