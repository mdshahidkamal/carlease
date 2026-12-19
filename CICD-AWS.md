# CarLease AWS deployment configuration

## Deployment architecture

CarLease packages the React frontend and .NET API into one Docker image. The Dockerfile builds the React application, copies the built files into the .NET API container's `wwwroot`, and serves the frontend and API from the same ECS-hosted application.

The frontend is not independently deployed to S3 by the current `frontend.yml` workflow. That workflow performs CI validation only. The API image workflow builds and publishes the combined frontend/API image.

## Git and deployment flow

The approved branch promotion model is:

```text
feature/* -> develop -> nonprod -> main -> production
```

- Pull requests into `develop` run backend and frontend CI.
- A merge to `develop` builds and publishes an immutable ECR image, then deploys it to nonprod when the `NONPROD_DEPLOY_ENABLED` environment variable is `true`.
- After nonprod validation, a pull request from `develop` to `main` promotes the same immutable ECR image to production after the production GitHub Environment approval. The production workflow runs on the resulting main-branch update and verifies that the commit is associated with a merged PR from `develop`.
- Database migrations remain a separate, reviewed operation.

See [CICD-GITHUB-FLOW.md](CICD-GITHUB-FLOW.md) for workflow triggers, GitHub configuration and release steps.

## AWS resources used by the workflows

- Region: `ap-southeast-2`
- Account: `996661624843`
- ECR repository: `carlease-api`
- ECS cluster: `carlease-cluster`
- Non-production ECS service: `carlease-api-nonprod`
- Production ECS service: `carlease-api-prod`
- ECS task execution role: `arn:aws:iam::996661624843:role/carlease/carlease-ecs-task-execution-role`
- ECS application task role: `arn:aws:iam::996661624843:role/carlease/carlease-api-task-role`

Task definitions:
- `ecs/task-definition-nonprod.json`
- `ecs/task-definition-production.json`

Both task definitions use Fargate, `awsvpc`, Linux X86_64 and container port 8080. The API exposes `/health`.

## GitHub Actions secrets and environments

Create GitHub Environments named `nonprod` and `production`.

### Repository-level secret

| Secret | Purpose |
|---|---|
| `AWS_PUBLISH_ROLE_ARN` | OIDC role used to push immutable images to ECR |

The publisher role's OIDC trust policy must allow:

```text
repo:mdshahidkamal/carlease:ref:refs/heads/develop
```

### nonprod environment

Secrets:
- `AWS_NONPROD_ROLE_ARN`
- `DATABASE_SECRET_ARN`
- `AUTH_OTP_PEPPER_SECRET_ARN` — Secrets Manager secret containing the OTP HMAC pepper

Variables:
- `NONPROD_DEPLOY_ENABLED` — set to `true` only after nonprod is ready
- `FRONTEND_URL`
- `AUTH_EMAIL_FROM` — verified Amazon SES sender address

### production environment

Secrets:
- `AWS_PRODUCTION_ROLE_ARN`
- `DATABASE_SECRET_ARN`
- `AUTH_OTP_PEPPER_SECRET_ARN` — Secrets Manager secret containing a random OTP HMAC pepper (string value)

Variables:
- `AUTH_EMAIL_FROM` — verified Amazon SES sender address
- `DB_HOST`
- `DB_NAME`
- `DB_PORT` (optional; defaults to 5432)
- `FRONTEND_URL`

Configure required reviewers for the production Environment. The production OIDC subject is:

```text
repo:mdshahidkamal/carlease:environment:production
```

The nonprod deploy role's OIDC subject is:

```text
repo:mdshahidkamal/carlease:environment:nonprod
```

Ensure each role has least-privilege ECR/ECS permissions and narrowly scoped `iam:PassRole` permissions for the CarLease ECS task roles.

## Database and authentication secrets

The GitHub Environment secret `DATABASE_SECRET_ARN` must identify an AWS Secrets Manager JSON secret with `username` and `password` keys. ECS injects those JSON keys as `DB_USERNAME` and `DB_PASSWORD`. `AUTH_OTP_PEPPER_SECRET_ARN` must point to a separate Secrets Manager string secret containing a random OTP HMAC pepper (at least 32 characters).

The database host, database name and port are provided as task environment variables. The ECS task execution role must be allowed to read the database secret, the OTP pepper secret and their KMS keys if customer-managed encryption is configured. The ECS application task role must allow `ses:SendEmail` scoped to the verified sender identity.

Never commit credentials, connection strings or secret values to Git.


## Database migration controls

The deployment workflows do not run EF Core migrations. For schema changes, generate and review the migration, back up the database, test the migration, and apply it through an authorized database administration process before deploying a compatible API version.

The booking email outbox is created by `backend/Data/migrate-transactional-email-outbox.sql`. Apply and verify it in non-production before enabling `Email__TransactionalNotificationsEnabled=true`; ensure the API database role can read, insert, and update the new table. The booking time-zone column is added by `backend/Data/migrate-booking-pickup-time-zone.sql` and must also be applied before deploying this API version. The feature is disabled by default, so this setting must be an explicit non-production task configuration change after migration.

Booking validation and email pickup times require standard .NET globalization and current operating-system time-zone data. Do not enable invariant globalization; custom runtime images must include ICU and time-zone data. Pickup time zones currently come from the customer's browser.

Apply `backend/Data/migrate-booking-payment-method.sql` before deploying the updated API or booking auto-rejection Lambda, which shares the booking model. Existing bookings remain unspecified; new bookings require Cash, Zelle or Credit Card. This records a preference and does not process a payment.

Apply `backend/Data/migrate-vehicle-rates.sql` before deploying the per-mile pricing API. Review the active fleet and configure a positive `RatePerMile` for every vehicle offered for booking; unpriced vehicles cannot be booked. The requested Chevrolet Outlander is not present in the seeded fleet, which contains a Chevrolet Suburban; its rate must be confirmed rather than assumed. Existing booking estimates are not recalculated when rates change.

Apply `backend/Data/migrate-vehicle-master.sql` after the rates migration and before deploying this API, including for databases created using `booking-schema.sql`. The migration leaves unknown legacy make, model and type values empty; administrators must complete these before editing a legacy vehicle. Grant the application database role SELECT and INSERT on `VehicleAudit` and SELECT, INSERT and UPDATE on `Vehicles` (the booking transaction uses a row lock). Create, update and status changes write vehicle and audit data in one database transaction. Verify migration and permissions in non-production before deployment.

Apply `backend/Data/migrate-payment-receipts.sql` after the booking and admin-login migrations, then apply `backend/Data/migrate-booking-actual-amount.sql` before deploying the API or booking auto-rejection Lambda. The latter backfills completed bookings from existing receipts; it does not treat estimates as payments. Apply `backend/Data/migrate-payment-receipt-pdf.sql` for existing databases that lack the legacy PDF column, and `backend/Data/migrate-payment-receipt-html.sql` before deploying the HTML receipt API. Grant the application role SELECT, INSERT and UPDATE on `PaymentReceipts` and the existing outbox permissions. Administrators complete the ride first, then save the actual amount received and payment type from its completed-ride details. Saving atomically updates the booking, replaces its current HTML receipt and queues a receipt email when notifications are enabled and the customer has a valid email address. Queued email is not proof of delivery; check the email worker and failure logs. Customers may view or download their HTML receipt after signing in.

New payment receipts are standalone HTML snapshots, attached to receipt emails and automatically downloaded after each successful payment save. The HTML design embeds the supplied banner artwork for offline use and offers view and download links to the administrator and customer. It does not include a QR code because its destination has not been specified. Older receipt data is retained, but its PDF/image downloads are no longer offered; to create an HTML snapshot, an administrator must save its completed payment again, which may queue another email. Previously queued PDF/image emails remain deliverable. A receipt is available only after an administrator records the actual amount for a completed ride. Browser settings may require the administrator to use the download link. An estimate is not a recorded payment.

The admin completed-rides filter shows the trailing seven days using completion timestamps in `BookingStatusHistory`. Older completed bookings without a recorded completion event cannot be dated and are not shown.

Vehicle images require an existing private S3 bucket configured with `VehicleImages__Bucket` and optionally `VehicleImages__Prefix` (default `vehicle-images`); no bucket or policy is created by the application. Uploads must decode as JPEG or PNG and are limited to 5 MB and 4096 pixels per dimension. Scope the task role's S3 read/write access to the configured prefix, block public access, enforce TLS and encryption at rest, and enable S3 access logging, CloudTrail data events and CloudWatch monitoring. Uploads use SSE-S3. Objects can remain unreferenced after replacement or a failed database update; review application logs and compare object keys with vehicle records and audit history before cleanup. S3 storage, requests and transfer incur [charges](https://aws.amazon.com/s3/pricing/). Do not enable image uploads until the bucket, policy, permissions and end-to-end behavior have been verified in the target environment.

Transactional mail reuses `Auth__EmailFrom`, the existing SES v2 client and the `AWS_REGION`/`AWS:Region` setting (default `ap-southeast-2`). Set `Email__AdminNotificationEmail` only if the initial `alerts@royallimoservice.us` default needs an environment override. Retry behavior can be tuned with `Email__MaximumRetryAttempts` and `Email__RetryDelayMinutes`. Do not change the production task definition or enable production notifications without separate approval. Before production rollout, verify `alerts@royallimoservice.us` in SES in the configured region, confirm production sending access, and scope the ECS application task role's `ses:SendEmail` permission to that verified identity.

The worker emits structured CloudWatch logs for queue, delivery, retry and permanent-failure outcomes. Administrators can inspect the most recent 100 permanent failures at `GET /api/admin/dashboard/email-notifications/failed`; recipient addresses are masked.

## Infrastructure boundary

The workflows deploy application images and ECS task definitions. They do not create or change:
- RDS databases or PostgreSQL schemas
- Secrets Manager secrets or secret values
- IAM roles or OIDC trust policies
- ECS clusters, VPCs, subnets or security groups
- Application Load Balancers, listeners or target groups
- DNS records or TLS certificates

These AWS resources remain independently managed. Validate their readiness before setting `NONPROD_DEPLOY_ENABLED=true) or merging a production release.
