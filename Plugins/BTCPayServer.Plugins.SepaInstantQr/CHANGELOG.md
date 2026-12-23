# Changelog

## 0.9.0.5 - unreleased

- The code of a Wise error is the first value shaped like a code: a value
  that is not one (an entry of `errors` or the member `code`) no longer hides
  a usable code that follows it, so the message, the server log and
  `bankErrorCode` keep the reason in that case too.
- The token notice of the Wise section names the whole registration endpoint
  with the store in it and the API key permission the call needs.

## 0.9.0.4 - unreleased

- A refused webhook registration can be told apart by a caller:
  - The `502` of a failed Wise or Revolut webhook registration (and of the
    Wise profile lookup ahead of it) carries, next to `detail`, the members
    `code`, `bank`, and - when the bank answered - `bankStatus` and
    `bankErrorCode`. `code` is `sepa-bank-unauthorized` (the bank answered
    `401` or `403`), `sepa-bank-refused` (any other error status) or
    `sepa-bank-unavailable` (no usable answer). A panel that does not show
    the text of a `5xx` can say what happened from these.
  - When Wise refuses the token for the registration, `detail` adds that a
    full access token is needed and that polling carries on.
- The Wise section of the settings page explains the two kinds of API token:
  a read-only one confirms payments by polling, a full access one is needed
  only for the webhook - with a warning about what such a token can do in the
  account.

## 0.9.0.3 - unreleased

- A refused webhook registration says why:
  - A failed Wise or Revolut webhook registration (and a failed Wise profile
    lookup ahead of it) answered `502` with the reason in `detail` and wrote
    nothing to the server log. A panel in front of the API that shows one
    "server error" for every `5xx` left the operator with nothing to go by.
    The reason is now a warning in the BTCPay log as well:
    `SEPA Instant QR: Wise webhook registration failed for store ...`.
  - A refused Wise request names the short error code Wise gave with it, e.g.
    `Wise API returned 401 for webhook subscriptions (invalid_token).`. Only a
    value shaped like a code is taken from the error body - its text can
    repeat the API token or the webhook address and is left out. From
    0.9.0.4 a code is words only (letters joined by `_`, `.` or `-`, no
    digits), so that no token or id can pass for one.
  - Seen live with this version: Wise answered `403` (`unauthorized`) to the
    webhook registration for a token that passed the backend test, and
    accepted it for a full access token of the same account. README notes
    which token the webhook needs.

## 0.9.0.2 - unreleased

- Slovak QR codes with Wise or Revolut:
  - Seen live with Wise: a payment made from a PayMe / PAY by square code was
    never confirmed. Both formats carry the payment reference as the SEPA
    end-to-end id only, and Wise reports just the remittance text of an
    incoming transfer, so the credit arrived with nothing to match it by.
  - For a store confirmed by Wise or Revolut the reference now also leads the
    message of a PayMe / PAY by square code, followed by the store's own
    message. The end-to-end id is unchanged, and so are the codes of every
    other backend and of the EU and CZ profiles. Revolut is included because
    it is matched by remittance text as well; that it hides the end-to-end id
    the same way was not tested live.
  - Wise credits are matched by the reference found inside the remittance
    text (as Revolut credits already were), not by the text as a whole, and
    in either letter case - a bank may pass the text on in capitals. A text
    naming more than one reference goes to manual review. `QR-` followed by
    more than 32 hex digits is not a reference and is not cut down to one.
  - A Wise credit without a reference number is still identified by its whole
    remittance text, so two such credits of one reference with different
    texts stay two bank events.
  - A payment made from a code issued before this version is not matched
    afterwards either; confirm it by hand.

## 0.9.0.1 - unreleased

- Wise with a token that may not read account details:
  - Seen on a live account (the personal and the business profile of one
    personal API token): Wise answers `403` (no SCA challenge) on
    `GET /v1/profiles/{id}/account-details`, while profiles and balances are
    served. This used to fail the whole backend with
    "Wise denied access (403 Forbidden)". The profile is now picked without
    account details - the configured Profile ID, else the business profile
    first - and the receiving IBAN is verified from the balance statement alone.
  - The statement's `bankDetails` is read in two shapes: an object with `iban`,
    and a list of bank details whose `accountNumbers` carry an entry of type
    `IBAN`. A balance with several IBANs verifies a payment when the IBAN the
    payment was requested for is among them. Wise documents the field only as
    "object or null"; the list shape is not confirmed against a live statement
    yet.
  - "Test confirmation backend" names the request Wise refused (balances,
    account details, balance statements) instead of pointing at the token and
    the SCA key for all of them. When Wise names no receiving IBAN at all, the
    test says so and lists the property names (no values) of the statement's
    `bankDetails`, so a shape this version does not read can be reported.
  - Confirmed on that account with this version: the business profile's
    balance statement is served after the SCA signature and names the
    receiving IBAN, so "Test confirmation backend" passes. Which region an
    account has to be based in for Wise to serve statements to a personal
    token is not established by this; a passing test remains the check.
- Webhook addresses without a separate setting:
  - The host names the server's reverse proxy serves it under are approved
    webhook addresses as well. They are read from the `VIRTUAL_HOST` variable
    of the BTCPay process, which btcpayserver-docker fills from `BTCPAY_HOST`
    and `BTCPAY_ADDITIONAL_HOSTS`. A control panel that passes such an alias as
    `publicBaseUrl` no longer needs it listed in
    `BTCPAY_SEPA_WEBHOOK_BASE_URLS`; that setting stays for addresses the proxy
    variable does not name.
  - Only plain DNS names count (no wildcard, no nginx-proxy pattern, no IP
    literal, no local name). They are taken as HTTPS under the server's root
    path. Any other `publicBaseUrl` is still refused with 400.

## 0.9.0.0 - unreleased

- Pluggable confirmation foundation:
  - Added `IPollingConfirmationSource` and refactored `SepaPollingHostedService`
    to drive registered polling backends generically with per-backend intervals.
  - Added `IWebhookConfirmationSource`, `SepaWebhookController`
    (`POST /plugins/sepa-instant-qr/webhooks/{backend}/{token}`), and the
    additive `SepaStoreWebhooks` table (SHA-256 hashed 256-bit store tokens).
  - Exposed `supportedBackends` in Greenfield `GET settings` for consumer
    capability discovery.
- **Revolut Business** confirmation backend (`revolut`):
  - Modern Business API Key authentication with optional Ed25519 request
    signing (`Revolut-Api-Timestamp` / `Revolut-Api-Signature`) and built-in
    Ed25519 key-pair generation (pure managed BouncyCastle).
  - Real-time Webhook v2 push (`TransactionCreated`, `TransactionStateChanged`)
    with HMAC-SHA256 `Revolut-Signature` + 5-minute timestamp verification and
    authoritative transaction fetch, plus 60 s catch-up polling for pending
    requests.
  - Full Contract v2 isolation: only `state == "completed"` incoming credits
    qualify, receiving IBAN is live-verified via `accounts/{id}/bank-details`
    against the immutable original payment request IBAN, and `revolut:{id}`
    prevents duplicate settlement across webhook and polling deliveries.
- **Wise** confirmation backend (`wise`):
  - Personal/Business API token authentication (`api.wise.com` /
    `api.wise-sandbox.com`) with automatic EEA/UK PSD2 Strong Customer
    Authentication (`x-2fa-approval` / RSA-SHA256 `X-Signature` challenge-response)
    and built-in RSA-2048 SCA key-pair generation.
  - Real-time `balances#credit` webhooks verified with Wise's official RSA-2048
    public keys (`X-Signature-SHA256`) and strict `profile_id` tenant binding,
    triggering an immediate authoritative `statement.json` sync, plus 60 s
    catch-up polling for pending requests.
  - Full Contract v2 isolation: only `CREDIT` deposits/transfers with structured
    `details.paymentReference` qualify, receiving IBAN is live-verified via
    `statement.json` `bankDetails.iban` / `/account-details`, and
    `wise:{balanceId}:{referenceNumber}` prevents duplicate settlement.
  - Not yet verified against a live EEA/UK account. Wise's API documentation
    currently limits balance statement access with personal tokens to accounts
    based in the US, Canada, Australia, New Zealand, Singapore and Malaysia.
    "Test confirmation backend" reads a statement, so a passing test is the
    check that an account can use this backend.
  - Fixed a startup DI cycle between `PaymentMethodHandlerDictionary` and
    `SepaPaymentMethodHandler` by lazily resolving confirmation sources.
- Webhook state:
  - Settings, credential, key and webhook actions of one store run one at a
    time, so a slow provider call cannot be overtaken by another writer and
    overwrite its result.
  - The webhook routing token and the credentials it is verified with are
    saved in one transaction. A registration the provider accepted but that
    could not be saved is withdrawn and the previous setup stays in place.
  - Changing the Wise profile or environment withdraws the webhook registered
    for the old one; polling continues until a new webhook is registered. This
    also holds when the environment is changed through `PUT settings`.
  - Changing the Revolut environment does the same for a Revolut webhook
    (registered automatically or by a pasted signing secret), from the settings
    page, `PUT settings` and `POST revolut/credentials`. The webhook URL stays,
    so it can be registered again in the new environment.
  - Removing a webhook or clearing credentials saves the local state first and
    only then asks the provider to withdraw the subscription, so a failed save
    leaves the working subscription in place.
  - While Wise is creating a replacement subscription the store reads as "no
    webhook registered". If the process stops at that point, the store keeps
    confirming by polling and shows that a webhook has to be registered again,
    instead of naming a subscription it can no longer receive.
  - The settings page saves webhook routes together with the credentials.
  - Pasting a manual Revolut signing secret keeps the webhook URL shown on the
    page, also when it replaces an automatically registered webhook.
  - "Test confirmation backend" for Wise resolves the receiving IBAN the same
    way a live credit does (the statement's IBAN wins over account details).
  - A webhook base URL may be a public IPv6 literal.
- Webhook destination:
  - A webhook is registered only for an address of this server that its
    operator approved: the Base URL set in Server Settings > Branding, or an
    alias listed in the new `SEPA_WEBHOOK_BASE_URLS` setting (environment
    variable `BTCPAY_SEPA_WEBHOOK_BASE_URLS`, comma- or semicolon-separated).
    An API key with store-settings permission can no longer subscribe a host of
    its choosing to a store's bank events - neither through `publicBaseUrl`,
    which now only picks among the approved addresses (anything else is refused
    with 400), nor through the host of its request.
  - **Before upgrading a server that is reached under more than one name:**
    list every alias a control panel passes as `publicBaseUrl` in
    `BTCPAY_SEPA_WEBHOOK_BASE_URLS`, otherwise automatic webhook registration
    through that alias is refused. Only the form of an address is checked
    (HTTPS, no local name, no private IP literal); verify yourself that the
    Base URL and every alias reach this server from the internet.
  - On the settings page a pasted Revolut signing secret is saved only for the
    webhook URL that was on display when the page was loaded; if the server's
    address changed in between, the page shows the current URL and asks to
    register that one.
  - `POST revolut/webhook/secret` takes an optional `webhookUrl`: the URL the
    client registered at Revolut. It is recorded as the store's webhook URL and
    refused unless it is this store's URL on an approved address.
  - With no approved address no webhook URL is shown or reported, instead of
    one built from the address of the request, and a manual Revolut signing
    secret is refused: there is no URL it could belong to.
  - When saving a newly registered Revolut or Wise webhook reports a failure,
    the database is asked what it holds before anything is withdrawn at the
    provider: a save that did commit is treated as the success it is, and a
    save whose outcome cannot be read leaves both subscriptions in place and
    says so. The same check decides what a failed attempt to put the previous
    Wise registration back is reported as.
  - A webhook URL on record whose address the operator has since withdrawn is
    still reported as the place the existing subscription delivers to, but it
    is no longer handed out for a new manual Revolut setup: the settings page
    shows the URL on an approved address as the one to register, and a signing
    secret (page or `POST revolut/webhook/secret` without `webhookUrl`) is not
    saved for the withdrawn address.
  - The settings (API and page) report the URL that was given to the provider
    when the webhook was registered (for a pasted Revolut signing secret: the
    URL on display at that moment), not one rebuilt from the current request.
    "Test confirmation backend" now says that it does not test delivery.
  - A registration whose answer did not arrive (timeout, dropped connection,
    unreadable answer) is looked up at the provider by its one-time URL and
    withdrawn, and a registration in progress is no longer abandoned when the
    caller disconnects.
- A settings save only applies to the settings as its writer read them. Within
  one BTCPay process writes of a store already ran one at a time; a writer in a
  second process on the same database is now refused with 409 (an error
  message on the settings page) instead of overwriting a webhook replacement
  or removal made in the meantime; so is the second of two first saves that
  race for creating a store's settings. A webhook registration that loses this
  way withdraws the subscription it has just created, and says so only when
  the provider confirmed it - otherwise the answer asks to check the
  provider's console.
- A Wise webhook replacement records the subscription it replaces before the
  new one is created. If the replacement stops half-way (the process is
  stopped), the next registration withdraws the leftover subscription as well
  instead of leaving it for the Wise console.
- Polling runs one loop per backend. A slow or unreachable provider delays
  only the stores of that backend; Fio and NOP stores keep their cadence
  during a Wise or Revolut outage.
- Known limits:
  - **Downgrade:** Revolut and Wise credentials live in the same encrypted
    record as the Fio and NOP credentials. Plugin versions before 0.9.0.0 do
    not know the new fields and drop them the next time they save that record
    (saving the settings page is enough). After going back to an older version and
    saving, re-enter the Revolut/Wise credentials and register the webhook
    again once 0.9.0.0 is installed.
  - Removing a webhook always revokes it locally (deliveries are rejected). The
    removal at the provider is attempted once; if it fails, delete the
    subscription in the provider's console. The same applies to a
    subscription left behind by a registration whose answer was lost when the
    provider could not be reached for the lookup either; such a subscription
    delivers to a URL of this server that routes nowhere.
  - BTCPay is meant to run as one process per database. With a second process
    a lost settings write is refused (see above), but the two do not wait for
    each other: when a save reports a failure although it committed and the
    other process changes the same store's webhook in that very moment, a
    registration can still end up naming a subscription that was withdrawn.
    Polling keeps settling payments in that case; register the webhook again
    if confirmations are no longer near-instant.
  - Removing a webhook or switching the confirmation backend does not stop a
    delivery that is already being processed: it can still settle the payment
    it reports, after the same checks against the bank and the invoice as any
    other.
  - Generating a new Wise SCA key replaces the stored one immediately. Upload
    the new public key to Wise right away - until then statement reads that
    need SCA fail.

## 0.8.2.0 - unreleased

- Integrate account-bound confirmation with the exact BTCPay 2.4.7 host and its
  dependency versions. This supersedes compatibility-only 0.8.1.1; it does not
  claim binary compatibility with older hosts.

- Bind automatic confirmations to the source store and original receiving account;
  preserve observed FIO account evidence and verify NOP integrity against invoice
  snapshots. Keep authorized manual confirmation separate.
- Expose confirmation contract version 2. External reports require verified bank
  origin and observed receiving-account evidence; legacy/incomplete reports remain
  review-only without consuming a valid corrected retry's delivery identity.
- Reserve scoped dedup identities before recording and preserve retry/reconciliation
  after recording failures. Keep public payment history diagnostic.
- Correct the NOP receipt timeline label. Provider and BTCPay transactions remain
  separate; no universal instant-verification guarantee is introduced.

## 0.8.0 - unreleased

- "Where is my payment": public NOP diagnostics
  (`GET https://kdejemojaplatba.kverkom.sk/api/v1/getTransactionHistory/{id}`,
  Finančná správa SR, no certificate) for every `QR-…` payment request -
  a link in the pending/review tables and Greenfield
  `GET payment-requests/{reference}/nop-history` (status found | not_found |
  invalid_id | unavailable plus the createdAt/indexedAt/matchedAt/
  publishedAt/receivedAt timeline, organization and reported amount).
  Read-only: NOP only knows ids it issued (NOP backends) or a bank reported,
  and it never exposes the creditor account, so nothing is settled from it.
  The official host is used directly - www.kdejemojaplatba.sk is a
  third-party viewer with its own IP rate limit.
- `PaymentReferenceGenerator.IsNopShaped()` - shared `QR-` + 32 hex check.


## 0.7.0 - unreleased

- Greenfield `POST payment-requests/report`: amount-verified confirmation
  for external channels (satflux bank-email/b-mail). Runs through the
  standard matching - mismatched amount/currency lands in manual review,
  never auto-settles.
- Confirmation polling tick lowered to 35 s (Fio bank minimum is 30 s per
  token) - Fio confirmations can arrive up to 25 seconds sooner.


## 0.6.1 - unreleased

- Friendly Fio diagnostics: the Test button now explains the documented
  token states (fresh tokens activate ~5 minutes after authorization;
  Fio delays ~30 s before rejecting an invalid token - the test caps the
  wait at 20 s so upstream proxies do not time out first; 409 = 30 s
  rate limit). The poller logs the invalid-token case without a stack
  trace.


## 0.6.0 - unreleased

- Fio banka confirmation backend (`fio`): certificate-free automatic
  confirmations via the Fio token API (read-only token generated in
  internetbanking, encrypted at rest). Polls the cursor endpoint every
  60 s for stores with pending requests; matches by payer reference
  (column27, SEPA end-to-end id), variable symbol or a QR-… id in the
  payment message; dedup per movement id. Greenfield API: POST/DELETE
  `fio-token`.
- Merchant "Mark as paid" button directly in the checkout - explicit
  per-store opt-in (`checkoutConfirmEnabled`, default OFF): the checkout
  page is public, so this is for counter-top POS devices the merchant
  controls, never e-commerce. Two-tap arming against accidental presses;
  settles through the standard matching path.
- Checkout shows the invoice currency instead of a hardcoded EUR (CZK
  follow-up).


## 0.5.0 - unreleased

- CZK invoices for the CZ profile: QR Platba is CZK-native, so the SPD
  payload now carries the invoice currency (`CC:CZK`, `PT:IP` = domestic
  CERTIS instant) and matching/settlement run in the request currency
  end to end. SK/EU profiles stay EUR-only (SEPA instant). The payment
  method appears on EUR invoices everywhere and additionally on CZK
  invoices when the store profile is CZ.


## 0.4.0 - unreleased

- Greenfield API for external control panels (satflux) under
  `/api/v1/stores/{storeId}/plugins/sepa-instant-qr`: settings GET/PUT,
  eKasa certificate upload (JSON, base64/PEM) and removal, backend test,
  pending/review payment-request listing and manual confirmation.
  Store-scoped API key with the `btcpay.store.canmodifystoresettings`
  permission; responses never contain certificate material or secrets.
- NOP certificate handling extracted into a shared SepaCertificateService
  used by both the settings UI and the API (identical validation:
  private-key presence, UTC validity window, eKasa subject).


## 0.3.0 - unreleased

- PAY by square QR variant for the SK profile (`SkQrVariant` store
  setting: `payme` default | `bysquare`). Payload per SBA "PAY by square
  specifications" 1.2.0: raw LZMA1 + CRC32 + base32hex, UTF-8 diacritics
  preserved, NOP reference carried as originator's reference information.
  PayMe remains the recommended variant with NOP auto-confirmation.


## 0.2.0 - unreleased

- NOP backend (Slovak state instant-payment notifications, project
  KVERKOM): `nop-mqtt` (per-store mTLS MQTT subscription, QoS 1 dedup,
  exponential-backoff reconnect, 2-hour REST catch-up) and `nop-rest`
  (NOP Lite polling fallback). eKasa cash-register certificate upload
  (PEM pair or PKCS#12, encrypted at rest; VATSK/POKLADNICA identity
  parsed from the subject), INT/PROD environment toggle, live-status
  test button. Payment references issued by NOP
  `generateNewTransactionId` with graceful local fallback.
  `dataIntegrityHash` verification per the SBA Standard for Push Payment
  Notification - mismatches route to manual review, never auto-settle.
- Aggregator note: GoCardless Bank Account Data closed to new signups
  (July 2025); an aggregator backend stays deferred until an operator
  contract with a successor (e.g. Enable Banking) exists.

## 0.1.0 - unreleased

- Initial version: `SEPA_INSTANT` payment method for EUR invoices with a
  checkout QR tab (SK PayMe /m/, CZ SPD, EU EPC QR), per-store settings
  (country profile, IBAN with mod-97 validation, beneficiary, tolerance),
  manual payment confirmation settling the invoice through BTCPay's normal
  lifecycle, pending/review tables, and the pluggable
  `IPaymentConfirmationSource` seam for the upcoming Fio, NOP (MQTT + REST)
  and GoCardless backends.
