# Release notes

## 1.1.0

- New admin endpoint `PUT /api/v1/plugins/email-confirm/stores/{storeId}/owners/{idOrEmail}`
  (policy `btcpay.server.canmodifyserversettings`): makes an existing user an Owner
  of a store. BTCPay 2.5.1 allows only two core store-user additions per minute and
  IP address, which stops software that creates stores for its users.
- The email confirmation endpoint is unchanged. Works on BTCPay 2.5.0 and later.

## 1.0.1

- Concurrent confirmations no longer fail: when `UpdateAsync` hits an Identity
  concurrency error and another request already confirmed the email, the
  endpoint returns `200 {emailConfirmed: true, changed: false}`.
- README: language tag on the endpoint code fence (markdownlint MD040).

## 1.0.0

- Initial release: admin Greenfield endpoint
  `POST /api/v1/plugins/email-confirm/users/{idOrEmail}/confirm-email`
  (policy `btcpay.server.canmodifyserversettings`), idempotent, returns
  `{emailConfirmed, changed}`.
