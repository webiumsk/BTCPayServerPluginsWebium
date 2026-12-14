# BTCPay 2.5.0 compatibility

The maintained line targets exact host commit `95bc38a49989f27b350713f3b170a581c71c7285` (tag `v2.5.0`). The host gitlink, source guard and CI workflow move together, as they did for 2.4.7. No upstream host source change is required. [The 2.4.7 record](BTCPAY_2_4_7_COMPATIBILITY.md) stays as history.

## Versions

| Plugin | Version | Minimum host | Change |
| --- | --- | --- | --- |
| Satflux Tickets | 2.2.3.3 | 2.5.0 | Code fix - ticket email |
| BTCPay Raffle | 1.3.2.7 | 2.5.0 | Code fix - store language |
| CashuMelt | 1.4.0.10 | 2.5.0 | Dependency alignment |
| SEPA Instant QR | 0.8.2.1 | 2.5.0 | Dependency alignment |
| LNAddressConnect | 1.0.4.2 | 2.5.0 | Rebuild only |
| Blitz | 1.0.3 | 2.5.0 | Rebuild only |
| Flash | 1.0.3 | 2.5.0 | Rebuild only |
| EmailConfirm | 1.0.3 | 2.5.0 | Rebuild only |
| Store Language API | 1.0.0 | 2.5.0 | New - added after the 2.5.0 upgrade |

These are source versions. No package was built, released or installed as part of this change.

## Upgrade order

Upgrade the host and these plugins in the same maintenance window.

- The new artifacts declare `>=2.5.0`, so a 2.4.7 host will not load them.
- Two older artifacts do not work on a 2.5.0 host:
  - Satflux Tickets 2.2.3.2 and earlier cannot send ticket or reminder email. They were compiled against MailKit 4, the host now ships MailKit 5, and the send call no longer binds.
  - BTCPay Raffle 1.3.2.6 and earlier read a store setting the host removed (`StoreBlob.DefaultLang`), which breaks the public raffle pages.
- The other six older artifacts were not exercised on a 2.5.0 host. Install the rebuilt versions rather than relying on them.

## Changed behavior

### Satflux Tickets - email goes through the host sender

Ticket and reminder email now opens its SMTP connection through the store's host email sender instead of the obsolete `EmailSettings.CreateSmtpClient()`. Two consequences:

- The host SSRF policy applies to an SMTP server a merchant configured for their store. A store SMTP host that resolves to a private or otherwise disallowed address is refused, exactly as it is for the host's own store email, unless the operator allows it in the host configuration.
- The operator's server-level SMTP relay is not subject to that check when a store uses it. This is the host's rule, not a plugin setting.

A refused connection is reported the same way as any other failed SMTP connection. Message content, recipient grouping and the Greenfield contract are unchanged.

### BTCPay Raffle - language follows the storefront language

BTCPay 2.5.0 replaced the per-store checkout language code with a storefront language: the name of an installed language pack, chosen under the store's general settings. The raffle now reads that setting and takes the language code from the pack's metadata.

The order is unchanged: `?lang=`, then the store's language, then the visitor's `Accept-Language`, then English. Raffle strings exist in English, Slovak and Spanish; any other store language falls through to the visitor's browser.

A store whose language pack is not installed on the server behaves as if it had no language of its own. The host migrates old language codes to pack names, but the packs themselves must be installed under Server Settings > Translations.

### Dependency alignment

Direct references are aligned with the versions the 2.5.0 host resolves: Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4, QRCoder 1.9.0, Microsoft.CodeAnalysis 5.12.0, Microsoft.EntityFrameworkCore.Design and Identity.EntityFrameworkCore 10.0.16. Test projects follow with MailKit/MimeKit 5.1.0, HtmlSanitizer 11.0.88, BTCPayServer.Lightning.Common 1.8.3, NBXplorer.Client 5.0.13 and the 10.0.16 Microsoft packages. No payment, recovery, fulfillment or migration code changed.

## Verification (2026-12-13)

All eight plugins build against the unmodified pinned host, and both host guards pass before and after the builds. Test suites ran against a disposable local PostgreSQL 17 with the same fixtures CI creates; nothing was skipped.

| Suite | Passed | Skipped |
| --- | ---: | ---: |
| Raffle | 42 | 0 |
| Blitz | 85 | 0 |
| CashuMelt | 165 | 0 |
| EmailConfirm | 4 | 0 |
| Flash | 96 | 0 |
| LNAddressConnect | 142 | 0 |
| Satflux Tickets | 230 | 0 |
| SEPA Instant QR | 174 | 0 |
| Total | 938 | 0 |

The Tickets client suite (`TicketSalesClientTests.cjs`) passes 13/13 from a copy outside the parent package scope, as described in the 2.4.7 record.

Store Language API 1.0.0 was added on 2026-12-14 and is not part of the figures above. It builds against the same pinned host and its own suite passes 24/24 (controller logic against a fake host, and the conditional settings write against a disposable PostgreSQL 17). Its endpoint was not called on a running 2.5.0 host.

Not verified here:

- No `.btcpay` package was built, and nothing was installed or started on a 2.5.0 host. Plugin loading, migrations on restart and the native UI are untested.
- The two Playwright suites (`native-rich-text-editor.test.cjs`, `ticket-type-order-ui.test.cjs`) need a running host and were not run.
- The SMTP change is covered by unit tests of the connection path and by reading the host sender. No message was sent through a real SMTP server, and the SSRF refusal was not provoked against a live host.
- The raffle language change is covered by unit tests of the pack-to-code resolution. It was not exercised with installed language packs.
- The failures of the older Tickets and Raffle artifacts on 2.5.0 are derived from what their packaged assemblies reference and from compiling the old sources against the new host. Neither old artifact was run on a 2.5.0 host.

## Local build note

After switching the host pin, a compiler server left running from earlier builds produced wrong Razor output for the Tickets views (shifted tag helper attribute values, hundreds of errors). The same sources build cleanly with `-p:UseSharedCompilation=false`. CI runners start clean and are not affected.
