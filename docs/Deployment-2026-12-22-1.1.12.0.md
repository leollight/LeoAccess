# Deployment Plan - `1.1.12.0` / Agent `1.3.34` (pending approval)

**Status:** not deployed. Production remains `1.1.11.0` / Agent `1.3.34` until this plan is approved.
**Scope:** second Access/Leon/account batch. Host Agent binaries are unchanged; Controller/backend move to `1.1.12.0`.

## Required database migration

Migration: `20261222091827_Phase2PricingAndAccountCodes`.

1. Take an encrypted PostgreSQL backup and verify restore.
2. Run `dotnet ef database update` before starting the new backend.
3. The migration:
   - drops and recreates the permanent AccountCode trigger while rewriting codes;
   - assigns `001AB` to the primary administrator;
   - rewrites every other existing 7-character AccountCode to a unique five-character code (`^[0-9]{3}[A-Z]{2}$`);
   - adds session `AccessLevel`, `LeonCharged`, `LeonReference` and `IsLocalTest`;
   - adds credit transaction references and their index;
   - adds administrator contact email/WhatsApp storage to `deployment_settings`.
4. Validate after migration:
   ```sql
   SELECT "Username", "AccountCode" FROM users ORDER BY "CreatedAt";
   SELECT count(*) FROM users WHERE "AccountCode" !~ '^[0-9]{3}[A-Z]{2}$';
   ```
   The second query must return `0`; exactly one row should be `001AB`.

The migration was applied, rolled back and applied again against a disposable PostgreSQL 17 database seeded with three 7-character accounts. The backfill produced `001AB`, `101AA` and `102AA`; the permanent-code trigger still rejected a later AccountCode update.

## Pre-deployment gates

- [ ] Encrypted backup completed and restore checked.
- [ ] Migration approved by the owner (existing AccountCodes are replaced).
- [ ] Production backend environment keeps `Relay__PublicBaseUrl=https://connect.leoaccess.online`.
- [ ] Release build and test evidence recorded (542 passed / 7 skipped / 0 failed; Debug/Release 0 warnings/0 errors).
- [ ] Package hashes recorded after publishing Controller/backend `1.1.12.0`.

## Deployment sequence

1. Stop the backend service.
2. Apply the EF migration.
3. Deploy the `1.1.12.0` backend and Controller packages; keep Agent `1.3.34`.
4. Start the backend and verify `/api/health` reports `status=ok`, `ready=true`, `databaseReady=true`.
5. Verify the Controller update feed serves `1.1.12.0`, the update ZIP SHA-256 matches, and the setup hash is recorded.
6. Sign in with username, email and Account ID; confirm the primary administrator sees `001AB` and `PRIMARY ADMINISTRATOR`.
7. Confirm a 5-Leon account is limited to View Only and a 15-Leon account can select Full Access.
8. Confirm a successful connection creates a debit with host/reference/amount/balance; cancel a failed attempt and confirm no debit.
9. Confirm Local PC connects free and Shared-Only with no Exclusive/Privacy controls.

## Rollback

- Application rollback: stop backend, deploy the previous `1.1.11.0` backend/Controller package, keep Agent `1.3.34`.
- Database rollback: `dotnet ef database update 20261216024719_StageCHostInvitationRequests` restores the 7-character AccountCode column, pads current five-character codes with `X`, restores the old check constraint and trigger, and drops the new session/credit/settings columns. This loses new session pricing/reference data and should be used only after restoring the encrypted backup if historical values matter.
- Restore the encrypted backup if the down migration is not acceptable.

## Known limitations

- Privacy Mode hardware-cursor/third-party capture isolation still needs the documented two-computer physical test.
- No code-signing certificate; packages remain development-unsigned and rely on SHA-256 manifests.
- WhatsApp delivery still depends on the configured number and the installed app/browser; Email Admin depends on the configured SMTP service.
