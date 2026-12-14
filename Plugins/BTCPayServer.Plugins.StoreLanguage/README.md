# Store Language API

Adds one store-scoped Greenfield endpoint that core BTCPay Server is missing:

```text
GET /api/v1/stores/{storeId}/plugins/store-language
PUT /api/v1/stores/{storeId}/plugins/store-language
```

- **Auth:** Greenfield API key for that store. `GET` needs `btcpay.store.canviewstoresettings`, `PUT` needs `btcpay.store.canmodifystoresettings` - the same permissions as the store settings themselves.
- **`GET` response:**

  ```json
  {
    "language": "Slovak",
    "serverLanguage": "English",
    "languages": [
      { "name": "English", "code": "en", "rtl": false },
      { "name": "Slovak", "code": "sk-SK", "rtl": false }
    ]
  }
  ```

  `language` is `null` while the store follows the server language. `languages` are the translations installed under Server Settings > Translations.
- **`PUT` body:** `{ "language": "Slovak" }`, or `{ "language": null }` to return the store to the server language. An empty or whitespace-only value, and a request without a body, clear the saved language the same way. An exact name wins; otherwise the name is matched without surrounding whitespace and then without regard to case, and saved in its installed spelling. A name that fits several installed translations only when case is ignored is refused. The response has the same shape as `GET`.
- **Errors:** `422 language-not-installed` for a language that is not installed (nothing is saved); `404 store-not-found`.

## Why

Since BTCPay Server 2.5.0 the language of checkout and the other customer-facing pages is a store setting - *Store Settings > General > Storefront language* - holding the name of an installed translation. The Greenfield store API neither returns nor accepts it, so a control panel that manages stores through the API (e.g. [satflux.io](https://satflux.io)) cannot offer the choice to its merchants. This plugin closes that gap and nothing else.

## Notes

- The language is saved with a conditional write: it only goes through while the store's settings are still the ones that were read, and is otherwise reapplied to the current settings. Saving a language therefore never rolls back another setting saved at the same moment.
- The endpoint only reads and writes the storefront language. It does not install, change or remove translations - that stays with the server administrator.
- A store can hold the name of a translation that is not installed (the 2.5.0 upgrade converts the old language codes to names). `GET` returns that name as it is; the host renders the store in the server language until the translation is installed.
- A caller can treat `404` on `GET` for a store it can otherwise read as "plugin not installed".

## Tests

```bash
STORE_LANGUAGE_TEST_CONNECTION="Host=127.0.0.1;Port=5432;Database=postgres;Username=postgres;Password=..." \
  dotnet test ../BTCPayServer.Plugins.StoreLanguage.Tests
```

The connection must point at a disposable PostgreSQL server and a user that may create databases: every database test creates its own database and drops it again. Never point it at a server that holds real data.

## Build

```bash
./build-plugin.sh
```

Produces `packaged/BTCPayServer.Plugins.StoreLanguage/<version>/BTCPayServer.Plugins.StoreLanguage.btcpay` - upload via BTCPay Server > Settings > Plugins.
