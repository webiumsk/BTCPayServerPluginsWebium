# SEPA Instant QR - BTCPay Server plugin

Adds **"SEPA Instant QR"** as a payment method next to Bitcoin/Lightning:
a EUR invoice shows a QR code that the customer scans with their banking
app, paying by instant SEPA credit transfer **directly to the merchant's own
bank account**. Designed as a free "terminal" satisfying the Slovak cashless
mandate (effective 1 May 2026) - QR-based instant transfers legally count as
cashless payment without a card terminal.

**The plugin never takes custody of funds.** SEPA payments settle on the
merchant's own account; Lightning stays self-custodial via BTCPay's native
capabilities.

## Account-bound confirmation (0.8.2.0)

This candidate combines the isolation repair with the exact BTCPay 2.4.7 host and
requires BTCPay >=2.4.7. Compatibility-only 0.8.1.1 does not include this repair.
Version 0.8.2.1 is the same repair rebuilt for BTCPay 2.5.0 and requires BTCPay >=2.5.0.

Automatic confirmation now binds the authenticated source store and observed
receiving account to the original invoice request before matching credit amount,
currency and reference. FIO statement receiving-account evidence is preserved;
NOP integrity uses the original invoice IBAN. Authorized manual confirmation is
a separate action. Public NOP history remains diagnostic only.

Settings expose `confirmationContractVersion: 2`. External bank-mail producers
must check this capability before reporting, and send observed `creditorIban`
plus `bankOriginVerified: true` only after independently verifying bank origin.
These fields cannot be inferred from expected invoice settings or sender text.
Legacy/incomplete reports return review and do not settle. Deploy the provider
before an updated consumer; older providers may ignore unknown evidence fields.

Recording failures remain retryable; source checkpoints must not advance past
failed processing. The plugin and BTCPay transactions are not atomic together;
same-reference retries retain the stable BTCPay payment identity. Preserve bank
evidence and account snapshots during recovery. No claim of universal instant
confirmation or arbitrary cross-reference crash atomicity follows from this repair.

## v0.1 scope

- Payment method `SEPA_INSTANT` (EUR invoices; the CZ profile also
  accepts CZK since v0.5 - hidden on any other currency).
- QR formats by store country profile:
  - **SK**: PayMe (SBA Payment Link Standard 2.0, type `/m/` dynamic QR,
    SCT Inst) - the same format the state NOP/"QR platby" initiative uses.
    The payment reference is NOP-shaped (`QR-` + 32 hex), so upgrading to
    automated NOP confirmation later changes nothing for the payer.
    Since v0.3 the SK profile can switch to **PAY by square** (SBA
    "PAY by square specifications" 1.2.0) - the long-established binary QR
    every Slovak banking app scans. Pick it when your customers' apps do
    not open PayMe links; note the payment reference then travels as
    originator's reference information, which not every bank propagates as
    the SEPA end-to-end id - PayMe stays the recommended variant with NOP
    auto-confirmation.
  - **CZ**: QR Platba (SPD 1.0), reference in `X-VS`, `PT:IP` instant flag.
    CZK invoices produce `CC:CZK` (domestic CERTIS instant - the native
    QR Platba flow). EUR invoices produce `CC:EUR`, which CZ banks route
    as a SEPA/foreign payment - UX varies per bank.
  - **EU generic**: EPC QR ("girocode", EPC069-12 v3.1, version 002).
- Confirmation backends: **Manual**, **Fio banka** (token API, no
  certificates - see below) and **NOP** (Slovakia, v0.2) - the merchant sees the transfer in their
  banking app and presses "Mark as paid" on the store's SEPA page
  (permission: modify store settings). Settlement runs through BTCPay's
  normal invoice lifecycle: webhooks fire, the POS shows paid.
- Store settings: country profile, IBAN (mod-97 validated), beneficiary,
  optional BIC/message, amount tolerance, per-store enable toggle.
- Pending/review tables: automated backends (from later versions) never
  auto-settle a mismatched payment - amount/currency mismatches land in
  "Needs review" for the merchant to decide.

## Automatic confirmation: NOP (Slovakia, v0.2)

The **NOP backend** turns confirmations fully automatic for Slovak
merchants: the payer's bank pushes an instant-payment notification to the
state NOP system (project KVERKOM) and the plugin receives it within
seconds over MQTT - the invoice settles while the customer is still at the
counter. Works for **every Slovak bank joined to the QR-payments scheme**
(Tatra banka and SLSP as of July 2026 per info-qrplatby.sk; coverage grows
with the cashless-payment law), independent of the merchant's bank having
an API.

- `NOP - instant notifications` (recommended): persistent mTLS MQTT
  subscription per store, QoS 1 with deduplication, automatic reconnect
  with exponential backoff and a 2-hour catch-up over REST after downtime.
- `NOP - polling fallback`: the same notifications fetched via the NOP Lite
  REST API every minute - for deployments where a persistent MQTT
  connection is impractical.
- Every notification's `dataIntegrityHash` (SHA-256 per the SBA Standard
  for Push Payment Notification) is verified; tampered or mismatched
  notifications go to "Needs review" and never auto-settle.
- Payment references are issued by NOP (`generateNewTransactionId`). If NOP
  is unreachable at invoice creation, a compatible local reference is used
  and confirmation degrades to Manual for that invoice.

Aggregator status (all-EU PSD2 account access): GoCardless Bank Account
Data stopped accepting new signups in July 2025; successor services
(e.g. Enable Banking) require a paid operator contract for multi-merchant
production use. See `docs/research/qr-formats.md` / `docs/research/nop.md`
and the aggregator notes in `docs/research/btcpay-plugin-patterns.md`.
An aggregator backend can plug into the existing confirmation seam once
that contract exists.

## Where is my payment - public NOP diagnostics

Every `QR-…` payment request in the pending/review tables links to **Where
is my payment**: the plugin asks the public NOP diagnostics API of Finančná
správa SR (`https://kdejemojaplatba.kverkom.sk/api/v1/getTransactionHistory/{id}`,
`kdejemojaplatba-i` for INT; no certificate, no API key) and shows the
timeline NOP has for that id - created, bank notification stored, matched to
the cash register, published, received - plus the organization and the
amount a bank reported.

What it can and cannot tell you:

- NOP only knows ids it **issued** (stores on a `nop-*` backend) or ids a
  bank **reported** for a notification-enabled account (Tatra banka, SLSP).
  References of manual/Fio stores are generated locally and answer
  "not found" even after the money arrived (and after Fio/b-mail settled
  the invoice) - unless a bank notification for an unregistered id ever
  gets stored (unverified as of 0.8.0, see docs/research/nop.md).
- The answer carries **no creditor account**. A payer could send the amount
  to their own notification-enabled account with your reference and NOP
  would still show a payment. The plugin therefore never settles from this
  data - confirm in your banking app (or let Fio/NOP/b-mail do it).
- The public host is rate limited per IP and refuses some ranges (403);
  the page says so instead of failing.

`https://www.kdejemojaplatba.sk` (the "explorer" link on the invoice page)
is a third-party viewer over the same endpoint; the plugin does not depend
on it.

## Merchant setup

1. Store settings → **SEPA Instant QR** (wallets nav).
2. Pick the country profile, enter IBAN + beneficiary name, save, enable.
3. Create a EUR invoice - the SEPA tab appears next to Bitcoin/Lightning.
4. Confirmation:
   - **Manual** (default, any bank): confirm under "Awaiting payment" once
     the transfer shows in your banking app.
   - **NOP** (Slovakia): upload your eKasa cash-register certificate and
     switch the backend - see below.

### Slovakia - NOP setup

1. Ask your bank to mark the business account as **"notifikačný"**
   (notification-enabled) for the QR platby service. Banks supporting it as
   of July 2026: Tatra banka, SLSP - check <https://www.info-qrplatby.sk/>
   for the current list (coverage grows with the cashless-payment law).
2. Get your **eKasa cash-register certificate** - the same identity your
   cash register uses (authentication package from the eKasa zone of the
   Financial Administration portal; VRP certificates download directly,
   ORP certificates come from your cash-register registration/vendor).
   Upload it (PEM pair or .p12/.pfx) in the plugin settings; the identity
   (VATSK / POKLADNICA) is read from the certificate automatically.
3. Choose environment: **INT** for testing against
   `api-erp-i.kverkom.sk` / `mqtt-i.kverkom.sk` (open, no whitelisting) or
   **PROD** (production operation launched by FR SR in March 2026 per
   info-qrplatby.sk).
4. Press **Test confirmation backend** - it performs a live mTLS status
   call and reports your certificate identity.
5. Payer-side support: bank apps implementing PayMe open the payment
   pre-filled; others fall back through the central payme.sk page.

If NOP is down when an invoice is created, the invoice still works - the
QR renders with a locally generated reference and the merchant confirms
manually for that one payment.

### Fio banka - certificate-free confirmations

For merchants with a Fio account (SK/CZ) the plugin confirms payments
without any certificates:

1. In Fio internetbanking open Settings → API and create a token with the
   **"watch the account only"** scope (validity up to 180 days; enable
   automatic renewal). The token must be **dedicated to this plugin** -
   Fio stores the download cursor per token.
2. Paste the token in the plugin settings and switch the confirmation
   backend to "Fio banka". Press "Test confirmation backend".
3. Note: a freshly generated token becomes active **about 5 minutes
   after its authorization** - until then Fio reports it as invalid
   (after a deliberate ~30 s delay). Wait a moment before testing.
4. Payments are picked up within ~60 seconds of arriving on the account.
   Matching uses the payer reference (SEPA end-to-end id), the variable
   symbol (CZ) or a `QR-…` id found in the payment message.

### Merchant confirm button in the checkout (POS only)

With **"Show a merchant Mark as paid button"** enabled in the settings
(default off), the checkout page itself offers a two-tap "Mark as paid"
button - the cashier confirms the transfer they just saw in their banking
app without leaving the POS screen. The checkout page is public, so only
enable this on counter-top devices the merchant controls - never for
e-commerce/online invoices; anyone viewing the page could press it.

### Counter-top POS setup

Use BTCPay's built-in **Point of Sale** app on a tablet/phone stand with the
store's checkout: the cashier types the amount, the customer picks the
Bitcoin/Lightning tab or the SEPA Instant QR tab and scans. No extra
hardware.

## Legal boundary

This plugin is **software only**: it renders payment instructions (QR codes)
for transfers between the customer and the merchant's own bank account and
records confirmations. It does not receive, hold, forward or exchange funds,
does not execute refunds (refund = the merchant sends a manual transfer from
their bank), and is not a payment service. Merchants should verify their own
regulatory and fiscal obligations - in particular, eKasa receipt duties
remain with the merchant's cash register (no fiscal integration in v1).

## Greenfield API (external control panels)

All endpoints live under
`/api/v1/stores/{storeId}/plugins/sepa-instant-qr` and require a
store-scoped API key with the `btcpay.store.canmodifystoresettings`
permission (`Authorization: token <apikey>`). Responses expose only
`nopCertSet` + the parsed identity - certificate material and passwords
never leave the server.

| Method | Path | Purpose |
|---|---|---|
| GET | `/settings` | Current settings (`configured: false` when unset; exposes `supportedBackends`) |
| PUT | `/settings` | Create/update settings; syncs the SEPA_INSTANT payment method on the store |
| POST | `/certificate` | Upload the eKasa certificate: `{ "pfxBase64", "pfxPassword" }` or `{ "certPem", "keyPem" }`, plus `nopEnvironment` |
| DELETE | `/certificate` | Remove the certificate (a NOP backend falls back to `manual`) |
| POST | `/fio-token` | Store the Fio API token: `{ "token" }` |
| DELETE | `/fio-token` | Remove the token (a fio backend falls back to `manual`) |
| POST | `/revolut/credentials` | Store Revolut Business API key, environment (`SANDBOX`\|`PROD`) and optional Ed25519 private key |
| DELETE | `/revolut/credentials` | Remove Revolut credentials and webhook (a revolut backend falls back to `manual`) |
| POST | `/revolut/signing-key/generate` | Generate an Ed25519 signing key pair; returns only `revolutPublicKeyPem` |
| POST | `/revolut/webhook/register` | Auto-register Revolut Webhook v2 (`TransactionCreated`, `TransactionStateChanged`) for the server's Base URL (see below) |
| POST | `/revolut/webhook/secret` | Store a manually configured Revolut webhook signing secret: `{ "signingSecret", "webhookUrl"? }` - `webhookUrl` is the URL that was registered at Revolut |
| DELETE | `/revolut/webhook` | Remove the Revolut webhook (60 s catch-up polling remains available) |
| POST | `/wise/credentials` | Store Wise API token, environment (`SANDBOX`\|`PROD`), optional `profileId` and optional RSA-2048 SCA private key |
| DELETE | `/wise/credentials` | Remove Wise credentials, SCA key and webhook (a wise backend falls back to `manual`) |
| POST | `/wise/sca-key/generate` | Generate an RSA-2048 SCA signing key pair for EEA/UK PSD2; returns only `wiseScaPublicKeyPem` |
| DELETE | `/wise/sca-key` | Remove the stored Wise SCA key |
| POST | `/wise/webhook/register` | Auto-register Wise `balances#credit` webhook (RSA-SHA256 verified) for the server's Base URL (see below) |
| DELETE | `/wise/webhook` | Remove the Wise webhook (60 s catch-up polling remains available) |
| POST | `/test` | Live test of the configured confirmation backend |
| GET | `/payment-requests?state=pending\|review` | Awaiting/needs-review payments (newest 100) |
| POST | `/payment-requests/report` | Amount-verified confirmation report: `{ "reference", "amount", "currency", "dedupKey"? }` - mismatches go to review |
| POST | `/payment-requests/{reference}/confirm` | Manual confirmation through the normal invoice lifecycle |
| GET | `/payment-requests/{reference}/nop-history` | Public NOP diagnostics timeline for a `QR-…` request (`status`: found, not_found, invalid_id, unavailable; read-only) |

Notes for integrators: PUT `/settings` rejects a `nop-*` backend until a
certificate is uploaded; upload the certificate first, then switch the
backend. Validation errors come back as RFC 7807 problem responses.

Webhook destination: `/revolut/webhook/register` and `/wise/webhook/register`
subscribe an address of this server that its operator approved, and nothing
else. Approved are the Base URL set in Server Settings > Branding, the host
names the operator's reverse proxy serves this server under, and the aliases
listed in the `SEPA_WEBHOOK_BASE_URLS` setting (environment variable
`BTCPAY_SEPA_WEBHOOK_BASE_URLS`, comma- or semicolon-separated, e.g.
`https://shop.example.org;https://pay.example.net`; restart BTCPay after
changing it). The proxy's host names are read from the `VIRTUAL_HOST`
variable of the BTCPay process, which a btcpayserver-docker deployment fills
from `BTCPAY_HOST` and `BTCPAY_ADDITIONAL_HOSTS` - an alias set up there needs
no further setting. Only plain DNS names count (no wildcard or pattern); they
are taken as HTTPS under the server's root path. The optional `publicBaseUrl`
field picks one of the approved addresses; without it the Base URL is used. Any other address is refused with 400, and so is a
registration when nothing is approved - the address a request arrived at does
not count, because the caller chooses it. Only the form of an address is
checked (HTTPS, no local name, no private IP literal); that it really leads to
this server from the internet is for the operator to verify. With nothing
approved no webhook URL is reported at all, so nobody is told to register one
by hand either, and a manual signing secret is refused. A client that registers the URL at Revolut itself passes it as
`webhookUrl` with the signing secret; it is accepted only as this store's
webhook URL on an approved address.
`revolutWebhookUrl` / `wiseWebhookUrl` in the settings report the URL that was
given to the provider at registration, also when the Base URL or the address of
the current request has changed since. That says where an existing
subscription delivers; it is not an invitation to register an address the
operator has withdrawn. When the reported Revolut URL is no longer on an
approved address, `POST /revolut/webhook/secret` without `webhookUrl` is
refused with 400 and names the URL to register instead, and the settings page
shows that URL as the one to register.

Settings writes of one store run one at a time inside a BTCPay process. Should
a second process work on the same database, a save only applies to the
settings as its writer read them: the write that lost is refused with 409
(an error message on the settings page) instead of overwriting or withdrawing
what the other one set up. That includes two first saves of a store that race
for creating its settings.

Payment reference and the bank: Wise and Revolut report the remittance text of
an incoming transfer, not its end-to-end id. The EU code (EPC) sends the
reference as that text. The Slovak codes (PayMe, PAY by square) send it as the
end-to-end id, so for a store confirmed by Wise or Revolut the reference also
leads their message, in front of the store's own message. The reference is
found inside the text whatever surrounds it and in either letter case; a text
naming two references goes to manual review.

Wise access: the backend needs profiles, balances and balance statements of
the token's profile. Account details are optional - Wise can refuse them (`403`,
seen with a live personal token), and the receiving IBAN is then verified
from the balance statement alone. With several profiles on one token and no
account details to tell them apart, the business profile is used unless a
Profile ID is set. `POST /test` names the request Wise refused; whether Wise
serves balance statements to a given token is only known from a passing test.
A webhook registration Wise or Revolut refuses answers `502` with the reason
(status, kind of request, the bank's error code) in `detail`, and as members
of the problem: `code` (`sepa-bank-unauthorized` for a `401`/`403` of the bank,
`sepa-bank-refused` for another error status, `sepa-bank-unavailable` when no
usable answer came back), `bank`, `bankStatus` and `bankErrorCode` (the last
two only when the bank gave them). It writes the same reason to
the BTCPay log - look there when a panel in front of the API shows only a
server error: `docker logs <btcpay container> 2>&1 | grep "SEPA Instant QR:"`.
Polling carries on without a webhook.

Wise token and webhooks: reading (profiles, balances, statements) works with a
read-only API token, registering the webhook does not. Seen live: with the
first token Wise answered `403` (`unauthorized`) to the webhook registration
while the backend test passed; with a full access token of the same account
the registration went through. A store that keeps a read-only token is
confirmed by polling alone. A webhook delivery does not replace the reading:
it only makes the server read the statement right away instead of at the next
minute.

A full access token can do more than read - the Wise API lets it create
recipients and transfers in the account (whether money can actually leave
depends on Wise's rules for the account). It is stored encrypted and never
displayed again, but it is a key to the account; where confirmation within a
minute is enough, a read-only token is the safer choice. The settings page
says so above the token field.

## Development

```bash
dotnet build Plugins/BTCPayServer.Plugins.SepaInstantQr -c Debug
dotnet test  Plugins/BTCPayServer.Plugins.SepaInstantQr.Tests
./Plugins/BTCPayServer.Plugins.SepaInstantQr/build-plugin.sh   # packs .btcpay
```

- Local run: point `DEBUG_PLUGINS` in
  `submodules/btcpayserver/BTCPayServer/appsettings.dev.json` at
  `bin/Debug/net10.0/BTCPayServer.Plugins.SepaInstantQr.dll`.
- EF migrations: `EfMigrations=true dotnet ef migrations add <Name> -o Data/Migrations --context SepaDbContext`
  (the env toggle copies BTCPayServer assemblies for the design-time load).
- Research notes with primary-source citations: `docs/research/nop.md`,
  `docs/research/qr-formats.md`, `docs/research/btcpay-plugin-patterns.md`.

## Manual QR test instructions (v0.1 acceptance)

1. Configure an SK store profile with a real IBAN, create a 0.10 EUR invoice.
2. Decode the QR (any QR reader): the payload must be a
   `https://payme.sk/2/m/PME?...` link whose `PI` matches the reference shown
   at checkout (golden tests cover the exact format).
3. Scan with at least one Slovak banking app (e.g. Tatra banka, George) -
   the payment form must open pre-filled with amount + IBAN + reference.
4. Pay (or not), press "Mark as paid" in store settings → the invoice
   settles, webhooks deliver, the POS shows the paid screen; the Lightning
   tab keeps working next to the SEPA tab.
