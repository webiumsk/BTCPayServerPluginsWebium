# Email Confirm API

Adds two admin Greenfield endpoints for software that manages BTCPay accounts. Both need a Greenfield API key with `btcpay.server.canmodifyserversettings` (server admin).

## Confirm a user's email

```text
POST /api/v1/plugins/email-confirm/users/{idOrEmail}/confirm-email
```

- **Response:** `200 {"emailConfirmed": true, "changed": true|false}`; `404` when the user does not exist.
- **Idempotent:** confirming an already-confirmed user returns `changed: false`. Callers can use this as a capability probe.

Changing a user's email (via `PUT /api/v1/users/me`) resets `EmailConfirmed`. Core BTCPay has no API to set it back - only the server admin UI checkbox. On servers with the *"Require a confirmed email to log in"* policy this permanently locks the account's API keys after any email change ("You must have a confirmed email to log in").

This plugin lets orchestration software (e.g. [satflux.io](https://satflux.io)) re-confirm an account it manages right after a legitimate email change, instead of a human clicking checkboxes.

## Make a user an Owner of a store

```text
PUT /api/v1/plugins/email-confirm/stores/{storeId}/owners/{idOrEmail}
```

- **Response:** `200 {"userId": "...", "changed": true|false}`; `404` with the code `store-not-found` or `user-not-found`; `409 already-store-user` when the user is in the store with another role, which stays as it is.
- **Idempotent:** a user who already is an Owner returns `changed: false`.

Since BTCPay 2.5.1 the core endpoint `POST /api/v1/stores/{storeId}/users` accepts two calls at once and then one every 30 seconds from one IP address, server administrators included. Software that creates a store for each of its users calls it from a single server, so the second store in a row fails. This endpoint has no such limit. It never creates accounts and sends no invitations.

## Security notes

- Email confirmation only flips `EmailConfirmed` - it does not change the email, password, roles or approval state.
- Both endpoints require the highest server-scoped permission; store-level or user-level keys cannot call them. The core API already lets such a key add an Owner to a store.
- Confirming an email you do not control does not grant anyone access; login still requires the account's credentials.

## Build

```bash
./build-plugin.sh
```

Produces `packaged/BTCPayServer.Plugins.EmailConfirm/<version>/BTCPayServer.Plugins.EmailConfirm.btcpay` - upload via BTCPay Server > Settings > Plugins.
