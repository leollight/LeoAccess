# Credit-code redemption removal (Stage 1 cleanup)

**Status:** source cleanup; not deployed and no database migration applied.

The obsolete single-use credit-code redemption feature has been removed from the
current source:

- `POST /api/credits/redeem`
- `GET/POST /api/credits/codes`
- `POST /api/credits/codes/{id}/revoke`
- `HostCreditService` redemption/code methods
- code-specific DTOs, Controller ViewModel/client code, diagnostics count and stale tests

The following active functionality remains unchanged:

- Leon wallet, balance and transaction history
- Administrator funding and reversal
- Activation-key initial credits
- Session reservation and charging
- Historical `CodeRedemption` transaction records

The `credit_redemption_codes` table and the historical
`HostCreditTransactions.CreditCodeId` column are intentionally retained. A
review-only script for their eventual removal is at
`docs/ReviewOnly-CreditCodeRemoval.sql`; it is not part of the Backend assembly and
must be approved separately before execution.
