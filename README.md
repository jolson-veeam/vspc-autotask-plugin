# Autotask PSA Integration for Veeam Service Provider Console

A custom integration service for **Veeam Service Provider Console 9.2 and later** (including 9.4) that replicates the
ConnectWise Manage plugin's feature set for **Autotask PSA**:

| Feature | What it does |
|---|---|
| **Companies** | Maps VSPC companies to Autotask companies — exact-name auto-mapping, fuzzy suggestions, manual mapping, and (experimental) VSPC company creation from an Autotask record. |
| **Billing** | Mirrors the CWM billing model onto Autotask: VSPC services → Autotask **Services**, company → **Contract** (≈ agreement), measured usage → **ContractServiceAdjustments** (≈ addition quantities), so recurring-service contracts always bill measured consumption. |
| **Ticketing** | Creates Autotask service tickets from VSPC triggered alarms with a configurable delay window, per-severity priorities and queue; closes tickets when alarms resolve, resolves alarms when tickets close, adds notes on re-trigger. |

The plugin is an ASP.NET Core (.NET 8) service **hosted entirely by the VSPC plugin manager** —
VSPC starts it, provisions its REST API key, and serves its admin UI inside the portal. SQLite
storage, DPAPI-encrypted secrets, and background workers run inside the plugin service. It talks to:

- **VSPC REST API v3 (3.6.2)** — plugin API key auto-provisioned by the VSPC plugin host (gRPC
  `getApiKey` + `discoverService`)
- **Autotask REST API v1.0** — API-only user + integration code, automatic zone discovery

## Quick start

```powershell
.\build.ps1   # runs the unit tests, then produces the signed package
# → build\VspcAutotaskPlugin.<version>.nupkg
```

Upload it in VSPC: **Configuration → Catalog → Upload Custom Plugin**. VSPC hosts the service,
issues its REST API key automatically, and serves the UI at `/plugins/{pluginId}/index.html`
(access limited to Portal Administrator / Portal Operator). Details:
[packaging/README.md](packaging/README.md).

On first open, a **configuration dialog** pops up automatically (CWM-style): connect to Autotask
(API user, secret, integration code → live validation → healthy status), then enable the
integration features — the VSPC connection is provisioned automatically. Reopen it any time via
**Dashboard → Configure Autotask connection…** (it also offers Disconnect). Then:

1. **Companies** → *Load companies* → *Auto-map exact matches*, then map the rest manually.
2. **Billing** → map services, pick a contract per company, select billed services, *Preview* then *Sync*.
3. **Settings → Ticket settings** → *Load Autotask picklists*, choose queue/statuses/priorities.
   **Ticketing** → enable the alarms that should create tickets.

Full walkthrough: [docs/setup-guide.md](docs/setup-guide.md) ·
Design details: [docs/architecture.md](docs/architecture.md) ·
Surfacing inside the VSPC portal: [packaging/README.md](packaging/README.md)

## Project layout

```
src/VspcAutotaskPlugin/
  Infrastructure/   SQLite access, DPAPI/AES secret protection, activity log
  Vspc/             VSPC REST API v3 client (auth, paging, filters, 202-async, 429 retry)
  Autotask/         Autotask REST client (zones, query paging, picklist cache, thread limits)
  Domain/           Settings models, service catalog (usage counters → billable units), billing period
  Storage/          Typed CRUD over mappings, ticket links, billing history
  Sync/             Company mapping, billing reconciliation, ticket lifecycle engines
  Plugin/           VSPC plugin-host integration (gRPC registration, API-key provisioning,
                    X-User-Uid auth, health/logs/purge endpoints)
  Workers/          Alarm poller, daily billing scheduler, 4-hour cache refresh
  Web/              REST endpoints for the UI (auth via the VSPC portal-user header)
  wwwroot/          Admin SPA (no build step, no external dependencies)
tests/              48 unit tests (matching, usage math, billing periods, ticket flow, query builder)
packaging/          Plugin package definition (manifest, nuspec, api.yml) + build script
```

## Verification status

- `dotnet build` clean, `dotnet test` **48/48 passing**.
- Plugin package built per the official KB4311 Plugin Template (structure verified against the
  template contract) and smoke-tested in plugin-hosting mode: manifest port binding,
  health/readiness probes, fail-closed X-User-Uid auth, graceful registration retries.
- The service refuses to start outside VSPC plugin hosting (clear console error, exit code 1).
- **Not yet exercised against live VSPC/Autotask tenants** — the API surfaces were built from the
  official VSPC 9.2 OpenAPI spec (3.6.2) and Autotask REST documentation, but the Catalog upload,
  instance-specific picklist values and a handful of documented-but-unverified behaviors (noted
  inline in code and in the setup guide) should be validated in a sandbox before production
  billing runs. Use billing **Preview (dry run)** first — it computes everything and writes nothing.

## Security notes

- The service binds loopback-only on the port assigned by `plugin.manifest.xml` (33847); the UI
  and API are reached exclusively through the VSPC portal proxy at `/plugins/{pluginId}/`.
- Requests are authenticated via the `X-User-Uid` header that VSPC attaches for signed-in portal
  users; the service verifies the user against VSPC and admits only Portal Administrator /
  Portal Operator roles (fail closed).
- Autotask secrets and the provisioned VSPC API key are encrypted at rest
  (Windows DPAPI, machine scope; AES-GCM elsewhere).

## License

- [MIT License](LICENSE)
- The Veeam UI packages in [src/UI/vendor/](src/UI/vendor/) (copied there from Veeam's plugin SDK, and compiled into the plugin's UI in the released package) are Veeam's proprietary UI Kit and are not covered by the MIT License. They are licensed separately under [src/UI/vendor/LICENSE.txt](src/UI/vendor/LICENSE.txt).
