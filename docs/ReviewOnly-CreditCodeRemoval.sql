-- REVIEW-ONLY SQL: eventual removal of obsolete credit-code redemption schema.
--
-- DO NOT place this script in the Backend assembly, run it automatically, or apply it
-- to production without explicit approval and a verified database backup.
--
-- The application stopped using these objects in the Stage 1 cleanup. The table and
-- the historical HostCreditTransactions.CreditCodeId column are intentionally retained
-- for existing transaction history.
--
-- Before running:
--   1. Take and verify a PostgreSQL backup.
--   2. Confirm no older Backend/Controller build still reads credit_redemption_codes.
--   3. Confirm every historical CodeRedemption transaction is acceptable without the
--      CreditCodeId reference (the transaction rows themselves are preserved).
--
-- Expected target: PostgreSQL / leoaccess_prod
-- This script is deliberately not an EF migration.

BEGIN;

-- Preserve the transaction rows; only the obsolete code reference is removed.
ALTER TABLE host_credit_transactions
    DROP COLUMN IF EXISTS "CreditCodeId";

-- Obsolete code table. No application code references it after Stage 1.
DROP TABLE IF EXISTS credit_redemption_codes;

COMMIT;

-- Verification after a future approved run:
-- SELECT to_regclass('public.credit_redemption_codes'); -- expect NULL
-- SELECT column_name
-- FROM information_schema.columns
-- WHERE table_name = 'host_credit_transactions'
--   AND column_name = 'CreditCodeId'; -- expect zero rows
