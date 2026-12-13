# 1.4.0.10 - BTCPay 2.5.0 compatibility

- Require the exact-tested 2.5.0 host for new rebuilt artifacts and align QRCoder and the PostgreSQL provider to the host versions.
- No payment algorithm, recovery or migration change.

# 1.4.0.9 - BTCPay 2.4.7 compatibility

- Require the exact-tested 2.4.7 host for new rebuilt artifacts and align QRCoder to the host version.
- Preserve payment, original mint/quote/payout recovery snapshots, unknown-settlement guards and schema. No payment algorithm or migration change.

## 1.4.0.8 - Lightning-exclusive checkout and unchanged-target re-enable

- Hide new Cashu checkout whenever any BTC-LN or BTC-LNURL wallet is configured,
  including excluded or unavailable Lightning methods. Block activation of empty
  old placeholders without creating mint quotes or breaking Lightning invoices.
- Preserve an already materialized quote only after exact store/invoice/quote
  binding to its durable row. Reuse its original payment request and evidence;
  never replace an unverifiable or partially materialized prompt with a new quote.
- Permit disabled-to-enabled with unchanged mint, unit, payout address, trust list
  and both fee caps under the existing exclusive store lease. Combined changes,
  destination changes and deletion retain outstanding-asset guards. Existing
  standalone fee/trust updates retain their previous behavior.
- Present receive-only LN-address backends accurately instead of an unsupported
  outbound-adapter warning, and retain access to existing recovery prompts.
- No migration, payment-state rewrite, core change or automatic orphan cleanup.

Direct-Lightning settlement of a BTCPay invoice does not determine whether a
separate Cashu quote funded. HTTP 400 remains unknown and its hold is retained.
The historical 1.3.1 description of orphaned rows as harmless is not evidence for
clearing unknown quote or recovery states in current versions. Keep original
snapshots and database/Data Protection backups. Upgrade approval and representative
staging acceptance remain separate from local build/test/package preparation.

## 1.4.0.7 - Stop retrying invalid mint quotes automatically

- Stop background polling and automatic settlement retries when a mint rejects a quote with HTTP 400.
- Keep affected legacy failures visible for manual review and preserve their recovery evidence; merchants can still explicitly retry.
- Refresh a legacy failed row only for HTTP 400. HTTP 404 and other failures retain their existing classification and safety holds.
- No database migration or payment-data rewrite.

## 1.4.0.5 - Phase-aware payment recovery and blocker diagnostics

- Reach existing original-payout reconciliation or restore-only issuance recovery
  without obsolete funding lookups when complete encrypted, quote-bound evidence exists.
- Preserve missing/corrupt/legacy evidence holds; never interpret funding HTTP 400/404
  as unpaid or settled. Old proof-only rows lacking issuance binding still need review.
- Serialize automatic retry counting, escalation and dispatch under the quote lease;
  preserve the 20-attempt cap and separate explicit manual resets.
- Add private-material-free payment blocker reasons, structural phases and safety
  breakdown counts to existing read endpoints. Completed rows may still retain evidence.
- Preserve exact payout identity, accounting idempotency, native recovery, schema,
  original destinations, existing safety predicates and the exact BTCPay 2.4.5 host.

Read [payment recovery limits](docs/AGENT_API.md#payment-recovery-and-blocker-diagnostics-1405)
before upgrading. Source/package readiness does not establish recovery of any live
payment. Keep the plugin database and Data Protection keys together; do not mix worker
versions or downgrade during active recovery. No database migration is required.

## 1.4.0.4 - Merchant change recovery API

- Add store-scoped, Greenfield-only change summary, export and verification routes.
- Expose exact sat amount strings, the unchanged 100 sat sweep threshold and explicit
  counts for unsupported units, unknown states and retained terminal sweep intents.
- Reuse native recovery and advisory locks. Export keeps the safety hold; verification
  requires mint-confirmed consumption and does not imply all store obligations are clear.
- Require strict JSON confirmation and return private, non-cacheable responses with
  fixed safe errors. Recovery proof-state failures log metadata only.
- Preserve native UI behavior, recovery evidence, keys and schema. Exact BTCPay 2.4.5
  host remains required for the maintained compatibility build.

Read [the API contract](docs/AGENT_API.md#merchant-change-recovery-api-1404) and
[settlement safety](docs/SETTLEMENT_SAFETY.md) before installation. Provider deployment
must precede new Satflux controls. Back up the database and Data Protection key ring;
no mixed worker versions or downgrade while recovery operations are active.

## 1.4.0.3 - Lightning checkout instructions

Checkout now instructs the customer to pay with a Lightning wallet, describes successful payment as Lightning, and waits for payment confirmation. The merchant settlement bridge continues to use Cashu internally. Invoice creation, payout verification, recovery, fee handling, schema and environment variables are unchanged. This release includes the 1.4.0.2 merchant recovery API and explicit retry guard.

## 1.4.0.1 - repair checkout quote creation

BTCPay checkout previously bypassed the hardened quote creation service and wrote new quotes without original mint/payout snapshots. Paid quotes then stopped in MANUAL_REVIEW with an incorrect legacy-payment message. Checkout and settlement now share one quote service that commits immutable settings and an encrypted mint quote ID before exposing an opaque checkout ID. It validates recovery support, amounts and store configuration under the same store lease. The service avoids payment-handler dependency cycles. Expected mint HTTP/JSON and invoice-validation failures produce controlled unavailable/error responses; requested cancellation propagates through both the recovery probe and mint quote request.

A previously funded 1.4.0 quote is not replaced or automatically assigned the current payout wallet. In the store's CashuMelt settings, use Cashu recovery to confirm that payment's original quote ID, mint URL and Lightning Address, then check/retry the same payment. Do not pay the funding invoice again. An already-issued legacy quote without original blinding data still needs mint-assisted recovery. This release does not alter production payments on installation or bypass outstanding-invoice checks.

Checkout integration tests exercise real BTCPay prompt creation, durable snapshot/opaque IDs, fake mint issuance/payout, real BTCPay payment recording, a lost payout response, and merchant-confirmed recovery of a 1.4.0-style funded row. All external payment responses are simulated.

## 1.4.0.0 - settlement safety

Durable NUT-09 issuance recovery, encrypted bearer assets, immutable payout settings, destination-bound settlement confirmation, cross-instance PostgreSQL locks, and a wallet-change safety API. Unknown spent-proof outcomes require evidence. Merchant recovery supports legacy original-settings confirmation and private export of small change. See [upgrade and recovery requirements](docs/SETTLEMENT_SAFETY.md); back up the database and Data Protection key ring and do not run mixed plugin versions.

# CashuMelt plugin — release notes

## 1.3.1.0 (parallel-fallback mode: quote only on activation)

When the store also offers BTC Lightning, the CashuMelt payment prompt is now
created deferred (per-method lazy activation): the mint quote and its settlement
record are created only when the Cashu method actually activates in checkout -
the Lightning prompt failed to create, or the customer picked the Cashu tab.

Previously every invoice minted a quote up front, so every Lightning-paid
invoice left an orphaned `PENDING`/`UNPAID` row in "Recent CashuMelt payments"
that could never settle. Pure-Cashu stores (no Lightning method, or Lightning
excluded from checkout) keep the immediate prompt, so their checkout QR is
available instantly. Existing orphaned rows from older versions are harmless
(their quotes are UNPAID - no funds involved) and can be ignored.

## 1.3.0.0 (NUT-08 fee-reserve change, NUT-02 keyset fees, NUT-07 checkstate)

Adopts the strongest techniques from the official cashubtc BTCNutServer plugin while keeping the CashuMelt design (no custodied customer ecash, LNURL payout, no wallet seed in the DB).

### NUT-08: unused Lightning fee reserve is no longer lost

- Every melt now sends blank outputs, so the mint returns the unused part of the fee reserve (previously ~1% of each payment was silently kept by the mint).
- Blinding data is persisted before the melt (`BlankOutputsJson`), so change survives crashes and lost responses - it is recovered from `GET /v1/melt/quote/{id}` during reconciliation.
- Change proofs accumulate per store (`CashuMeltChangeProofs` table) and a background sweep melts them to the merchant Lightning address once at least 100 sat is available (sat-unit only). Rows stuck in `SWEEPING` after a crash are reconciled via NUT-07. The settings page shows "awaiting sweep" and "swept" totals.

### NUT-02: keyset input fees

- `input_fee_ppk` is read from `GET /v1/keysets` and included in the forward amount and fee checks. Previously a fee-charging mint rejected every melt for insufficient inputs.

### NUT-07: proof state as the source of truth

- `POST /v1/checkstate` is consulted: before re-melting when the prior melt quote is gone (catches payments completed under a lost quote id), as confirmation of "already spent" (code 11001) before finalizing, and as fallback when the melt-quote state check keeps failing.

### Upgrade

Install **1.3.0.0**; the schema migrates automatically (new table + one column). No settings changes required.

---

## 1.2.0.7 (melt settlement reliability: fee reserve, NUT-05 state, already-spent reconciliation)

Three related fixes for payments that minted correctly but failed or hung during the melt to the merchant Lightning address.

### Fee reserve exceeded the buffered amount (payments above ~10 000 sat failed)

- **Cause:** The routing fee buffer withheld before resolving the merchant invoice was hard-capped at 100 sat, while mints typically reserve max(2 sat, 1% of amount). For any payment above ~10 000 sat the quoted reserve exceeded the buffer and settlement failed hard.
- **Fix:** The buffer estimate is now max(2 sat, 1%) uncapped (`CashuMeltFeePolicy.EstimateFeeBufferSat`). If the quoted reserve still exceeds it, the forward amount shrinks to `minted - reserve` and a fresh invoice + melt quote is requested (up to 3 attempts) instead of failing.
- **Symptom:** `Lightning routing fee reserve (N sat) is too high for this payment (M sat minted)` on amounts over ~10 000 sat.

### Successful melt reported as failed (NUT-05 state not parsed)

- **Cause:** The melt response DTO only read the legacy `paid` bool and `proof` preimage field. Newer mints send `state` (`UNPAID | PENDING | PAID`) and `payment_preimage`, so a successful melt deserialized as unpaid.
- **Fix:** `state`/`payment_preimage` are parsed and authoritative (legacy `paid` still honored). `PENDING` is treated as in-flight (poll again), not as failure. A stored melt quote id is reconciled via `GET /v1/melt/quote/bolt11/{id}` before any repeated melt.
- **Symptom:** Merchant received the Lightning payment but the plugin showed `Mint did not confirm Lightning payment` and the invoice never settled.

### Endless retry on "proofs already spent" (code 11001)

- **Cause:** After a lost melt confirmation, every retry created a fresh melt quote and re-sent the same proofs; the mint's `400 {"code": 11001}` was treated as a transient HTTP error, so settlement looped forever.
- **Fix:** Mint protocol errors are parsed into a typed exception. Code 11001 is treated as proof that an earlier melt succeeded (proofs are single-use and never leave the plugin), so the settlement completes and the payment is recorded in BTCPay. The preimage cannot be recovered in this path and is left empty.
- **Symptom:** `Retry ran but settlement is still in progress` on every retry, with `proofs already spent` in the server log.

### Upgrade

Install **1.2.0.7** and use **Retry settlement** on any stuck payment: reconciliation now completes it instead of re-melting.

---

## 1.2.0.5 (fix Greenfield PUT /settings body binding)

### Satflux / API: `Request body must be a JSON object`

- **Cause:** Since 1.1.0.0, `PUT /api/v1/stores/{storeId}/plugins/cashumelt/settings` used `[FromBody] JsonElement`, which did not bind on PUT in plugin controllers (body arrived as `Undefined` even with valid JSON).
- **Fix:** Read and parse `Request.Body` explicitly with `JsonSerializer.DeserializeAsync<JsonElement>`.
- **Symptom:** GET settings worked; PUT always returned 400 with `{ "error": "Request body must be a JSON object" }`. Other Greenfield PUT endpoints (e.g. store update) were unaffected.

### Upgrade

Install **1.2.0.5** on BTCPay Server, then retry saving Cashu settings from Satflux or any Greenfield client.

---

## 1.2.0.4 (quieter mint poll logs for network errors)

### Checkout poll when the mint is unreachable

- `GET /plugins/cashumelt/poll/{quoteId}` already treated `HttpRequestException` (e.g. *Network is unreachable*) as **transient** with `retryAfterSeconds` — behavior unchanged.
- Logs no longer attach the full exception stack for these expected failures; one line with `cashumelt_mint_poll_transient`, `mintHost`, `quote`, and `reason` (e.g. `socket_NetworkUnreachable`).
- Broader catch covers timeouts, I/O errors, and invalid JSON from the mint on poll.

### Upgrade

Install **1.2.0.4**. If polls keep failing, verify connectivity from the BTCPay host to your configured `mintUrl` (e.g. `curl https://your-mint/v1/info`).

---

## 1.2.0.3 (EF migration baseline for existing databases)

### Startup warning: `relation "CashuMeltStoreSettings" already exists`

- Databases created earlier by the idempotent SQL schema creator had tables but no EF `__EFMigrationsHistory` rows. On upgrade, `MigrateAsync` tried to run `InitialCreate` again and logged a warning before falling back to the schema creator.
- **`CashuMeltEfMigrationBaseliner`** inspects the live schema and stamps satisfied migrations into history before `MigrateAsync`, so only missing changes are applied.
- If a migration still hits `42P07` / `42701`, history is baselined again and migration is retried once.

### Upgrade

Install **1.2.0.3** (includes 1.2.0.2 checkout and schema fixes). The `42P07` warning on startup should disappear; behavior is unchanged if you already relied on the schema creator fallback.

---

## 1.2.0.2 (Raffle checkout, SATS invoices, payout address validation)

### Checkout crash with BTCPay Raffle (and other apps)

- `CashuMeltCheckoutModelExtension` no longer throws when the CASHU payment prompt is missing or incomplete (failed mint quote at invoice creation). Checkout falls back to BTCPay's default UI instead of triggering plugin disable.
- **SATS-denominated invoices** (e.g. raffle tickets): mint amount is taken from `invoice.Price` in satoshis instead of incorrectly multiplying BTC-denominated `due` by 10⁸.
- New helper `CashuMeltAmountCalculator` (unit-tested).

### Merchant Lightning address (payout)

- Saving enabled settings now **probes LNURL-pay** on the configured Lightning address so misconfiguration is caught in the CashuMelt settings UI / API, not only after a PoS or settlement failure.
- Settings help text clarifies this address is for **post-payment melt payout**, not the store's customer-facing Lightning checkout.

### BTCPay Raffle plugin

- After ticket purchase, checkout redirect includes the store's **default payment method** when supported on the invoice (LN-only, Cashu-only, or mixed stores).

### Upgrade

1. Install **1.2.0.2** (includes 1.2.0.1 schema fixes).
2. Re-enable CashuMelt / Raffle in **Settings → Plugins** if they were disabled.
3. Re-save CashuMelt settings to validate the merchant payout Lightning address.

---

## 1.2.0.1 (fix plugin disabled after upgrade)

**Symptom:** BTCPay disables CashuMelt after installing 1.2.0.0; logs may only show `Skipping disabled plugin` on restart, or a one-line `Configuration error` without a stack trace.

**Cause:** Installations that rely on the idempotent SQL schema creator (common when EF migrations did not run) were missing the new `RetryCount`, `NeedsManualReview`, and `FailureReasonCode` columns. The first query against payment rows (settings UI, API, or background reconciliation) threw a PostgreSQL `42703` error; BTCPay then disabled the plugin.

**Fix:**

- `CashuMeltSchemaCreator` now adds the 1.2.0 retry-tracking columns and partial index.
- EF migrations include `[Migration(...)]` attributes so `MigrateAsync` discovers them reliably.
- `PluginMigrationRunner` falls back to the schema creator on any migration failure (not only `42P01` / `42703`).

### Upgrade from 1.2.0.0

1. Remove `BTCPayServer.Plugins.CashuMelt` from `plugins/disabled` if present (or re-enable via **Settings → Plugins**).
2. Install **1.2.0.1** and restart BTCPay Server.
3. Optional SQL check:

```sql
SELECT column_name FROM information_schema.columns
WHERE table_schema = 'BTCPayServer.Plugins.CashuMelt'
  AND table_name = 'CashuMeltPaymentRequests'
  AND column_name IN ('RetryCount', 'NeedsManualReview', 'FailureReasonCode');
```

---

## 1.2.0.0 (retry tracking, keyset safety, failure reason codes)

Inspired by a comparison with the [BTCNutServer](https://github.com/cashubtc/BTCNutServer) plugin.

### Retry count + manual review escalation

- Every automatic retry attempt by `CashuMeltReconciliationHostedService` increments `RetryCount` on the payment row.
- After **20 consecutive failed attempts** the row is flagged `NeedsManualReview = true` and skipped by background reconciliation.
- The UI shows a red **Manual Review** badge and a **Manual retry** button; clicking it resets `NeedsManualReview = false` and `RetryCount = 0` so automatic retries can resume if the underlying issue is resolved.
- API (`GET /payments`, `GET /payments/{quoteId}`) returns three new fields: `retryCount`, `needsManualReview`, `failureReasonCode`.
- CSV export adds columns `retry_count`, `needs_manual_review`, `failure_reason_code`.

### Machine-readable failure reason codes

New class `CashuMeltFailureReasons` with string constants:

| Code | Meaning |
|---|---|
| `mint_poll_error` | Mint returned a permanent error while polling quote state |
| `trusted_mint_violation` | Configured mint URL is not in the trusted mint list |
| `mint_proof_failed` | Failed to obtain proof tokens from the mint |
| `keyset_conflict` | Mint returned a proof with an unexpected keyset ID |
| `ln_address_unresolvable` | LNURL resolution of the merchant Lightning address failed |
| `melt_quote_failed` | Melt quote request failed |
| `fee_too_high` | Lightning routing fee reserve exceeds the configured cap |
| `melt_failed` | Mint did not confirm Lightning payment |
| `amount_too_small` | Minted amount too small to cover the routing fee buffer |
| `max_retries_exceeded` | Exceeded 20 automatic retry attempts — manual review required |

### Keyset conflict detection

- After `MintTokensAsync`, every returned `BlindSignature.Id` is checked against the `keyset.Id` obtained from `GetKeysAsync`.
- A mismatching keyset ID immediately aborts minting and records a `keyset_conflict` failure, preventing proof loss from cross-mint collisions.
- Grep: `cashumelt_keyset_conflict invoice=… quote=… expectedKeysetId=… actualKeysetId=…`

### Exception hierarchy

- `Errors/CashuMeltException` — abstract base
- `CashuMeltUserException` — message is safe to surface to the customer
- `CashuMeltSystemException` — internal error; customer sees a generic message

### Database migration

New EF migration `AddRetryTracking` (`20260517000000`):
- `CashuMeltPaymentRequests.RetryCount` — `integer NOT NULL DEFAULT 0`
- `CashuMeltPaymentRequests.NeedsManualReview` — `boolean NOT NULL DEFAULT false`
- `CashuMeltPaymentRequests.FailureReasonCode` — `varchar(100) NULL`
- Partial index on `NeedsManualReview = true` for efficient operator queries

### Upgrade

1. Back up the PostgreSQL database.
2. Install plugin version `1.2.0.0`.
3. Restart BTCPay Server — the migration runs automatically on startup.
4. Verify: existing rows have `RetryCount = 0`, `NeedsManualReview = false`.

---

## 1.1.0.0 (merchant controls, reconciliation, ops UX)

- **Non-custodial by design:** proofs remain only for the short mint→melt bridge; no customer ecash wallet.
- **Trusted mint URLs** (optional): multiline HTTPS allow-list; primary mint must match when the list is non-empty.
- **Melt fee reserve caps** (optional): max sat reserve and/or max percent of minted amount; rejects melt if the mint quotes excessive LN routing reserve.
- **Background reconciliation** (`CashuMeltReconciliationHostedService`): retries `MELT_COMPLETE` BTCPay accounting, polls stale `PENDING`, and occasionally retries `FAILED` rows that still have stored proofs.
- **Settings UI:** filters on recent payments, CSV export (includes NUT-23 poll URL), invoice link, mint poll + `lightning:` link.
- **API:** settings DTO adds `trustedMintUrls`, `maxMeltFeeReserveSats`, `maxMeltFeeReservePercentOfMinted`; payment list/detail add `mintQuotePollUrl`.
- **DB:** EF migration `AddMerchantRiskControls` + schema creator `ALTER` for new store columns; index on `SettlementState`.
- **Transaction link provider** for `CASHU` (no public explorer URL; avoids missing provider issues).

## 1.0.0.3 (settlement ordering + ops, observability, integrators)

### BTCPay invoice vs plugin settlement (no more “invoice Settled without forward” on new flow)

- **BTCPay `InvoiceStatus.Settled`**: set only after `AddPayment` + `ReceivedPayment` run **after** a successful mint **melt** (Lightning forward to the merchant LN address).
- **Plugin `SettlementState`**:
  - `PENDING` — waiting on mint quote, mint proofs, transient forward errors, or mint HTTP backoff.
  - `MELT_COMPLETE` — forward succeeded; BTCPay row write is retried on poll or `POST .../payments/{quoteId}/retry`.
  - `SETTLED` — forward + BTCPay accounting complete.
  - `FAILED` — terminal error; `SettlementError` set (grep `cashumelt_settlement_failed`).

### Database migration

- **No new EF migration** for `1.0.0.4`: `SettlementState` remains a string column; `MELT_COMPLETE` is a new value only.
- **No automatic backfill job** in-plugin for legacy rows. See below.

### Production upgrade (smoke)

1. **Backup** PostgreSQL (BTCPay DB).
2. Install plugin version **1.0.0.3** (settlement ordering, structured log tokens, poll try/catch, mint **HTTP 500** as transient on quote poll, docs in `RELEASE_NOTES.md` / `docs/AGENT_API.md`).
3. Restart BTCPay Server; confirm startup migrations complete without errors.
4. **Smoke**: one small test invoice — in logs, for a successful payment, expect in order (same `invoice` + `quote`):
   - `cashumelt_mint_proof_ok`
   - `cashumelt_forward_ok`
   - `cashumelt_btcpay_recorded`
   - `cashumelt_settlement_complete`
5. **Rate limit**: trigger or simulate mint **429** — `GET /plugins/cashumelt/poll/{quoteId}` must return **200** with JSON (no 500); optional `retryAfterSeconds`.

### Stuck / legacy rows (pre–settlement-order fix)

**Symptom (old bug):** BTCPay invoice already **Settled**, merchant did not receive Lightning, plugin row stuck `PENDING` or inconsistent.

**New version does not auto-reverse BTCPay** or re-melt without proofs.

**Recovery options:**

1. **If `MintedProofsJson` still present** (`FAILED` or `PENDING` with proofs): call  
   `POST /api/v1/stores/{storeId}/plugins/cashumelt/payments/{quoteId}/retry`  
   (Greenfield + `CanModifyStoreSettings`) or fix config and let checkout poll continue.
2. **If proofs were cleared / melt unknown / invoice already Settled:** treat as **incident**: use BTCPay + mint tooling; you need **`QuoteId`** (and mint URL from store settings) to reconcile with the mint operator. Plugin cannot recreate spent proofs.
3. **`MELT_COMPLETE` after upgrade:** poll or **retry** endpoint retries **BTCPay only** (forward already done).

### Observability (grep)

| Token | Meaning |
|--------|---------|
| `cashumelt_settlement_complete` | End-to-end success (after BTCPay recorded). |
| `cashumelt_settlement_failed` | Terminal failure (`FAILED` + message). |
| `cashumelt_forward_ok` | Melt paid merchant invoice (pre-BTCPay record). |
| `cashumelt_btcpay_recorded` | Payment row + event published. |
| `cashumelt_mint_proof_ok` | Proofs minted and stored. |
| `cashumelt_mint_poll_transient` | Mint returned 429/500/502/503/504 (logged from `CashuMeltMintClient`). |
| `cashumelt_forward_retry` | Transient forward/melt; poll again. |
| `cashumelt_btcpay_accounting_retry` | `MELT_COMPLETE` or BTCPay write still pending. |

Structured fields on many lines: `invoice=…`, `quote=…`, `phase=…`, `amountSat=…`.

### Integrators (Satflux / agents)

See [docs/AGENT_API.md](docs/AGENT_API.md) for **Poll** and **retry** JSON changes (`retryAfterSeconds`).
