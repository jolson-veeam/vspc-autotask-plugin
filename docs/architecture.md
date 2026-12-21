# Architecture

## Concept mapping (ConnectWise Manage plugin → this plugin → Autotask)

| CWM plugin concept | This plugin | Autotask entity |
|---|---|---|
| Company mapping (name auto-map + manual) | `company_mappings` + `NameMatcher` | `Companies` |
| Agreement (per company) | contract selection in `company_billing` | `Contracts` (recurring service type) |
| Product (per VSPC service) | `service_mappings` (existing / create / skip) | `Services` |
| Addition + quantity sync | `BillingSyncService` reconcile loop | `ContractServices` + `ContractServiceAdjustments` (write) / `ContractServiceUnits` (read) |
| Service board | ticket queue | `Tickets.queueID` |
| Warning/Error ticket priority | per-severity priority settings | `Tickets.priority` |
| Delay time before ticket | `TicketingSettings.DelayMinutes` + Pending state | — |
| Bidirectional status sync | alarm sweep + open-ticket status poll | `Tickets.status`, `POST /alarms/active/{uid}/resolve` |
| 4-hour data sync | `CompanyWorker` cache refresh | — |
| Refresh Data buttons | per-view refresh/poll/sync actions | — |

## Components

```
┌─────────────────────────────  ASP.NET Core host (net8.0)  ─────────────────────────────┐
│                                                                                         │
│  wwwroot SPA ──► Web/Api.cs (portal-user-gated REST)     Workers/                       │
│                      │                                    ├ TicketWorker (poll loop)    │
│                      ▼                                    ├ BillingWorker (daily)       │
│  Sync engines: CompanySyncService · BillingSyncService ◄──┴ CompanyWorker (4h cache)    │
│                · TicketSyncService · TicketFlow (pure)                                  │
│         │                          │                                                    │
│         ▼                          ▼                                                    │
│  Vspc/VspcClient            Autotask/AutotaskClient                                     │
│  (token/apikey, paging,     (zone discovery, query paging,                              │
│   filter, 202-async, 429)    picklist cache, 429 backoff)                               │
│         │                          │                                                    │
│  Storage/Store + Infrastructure (SQLite · DPAPI secrets · ActivityLog)                  │
└─────────────────────────────────────────────────────────────────────────────────────────┘
```

All state is in one SQLite file (WAL mode): `settings` (encrypted connection settings, feature
toggles, ticket/billing settings), `sync_state` (caches, watermarks),
`company_mappings`, `service_mappings`, `company_billing`, `alarm_rules`, `ticket_links`,
`billing_adjustments`, `activity_log`.

## Ticket lifecycle state machine

`ticket_links` keyed by VSPC **active alarm UID** (one row per triggered alarm):

```
                     alarm Warning/Error (template enabled, company mapped)
        (none) ─────────────────────────────────────────────► Pending (dueAt = now + delay)
        Pending ──alarm resolved/acknowledged/info──────────► Cancelled
        Pending ──dueAt reached & alarm re-checked alerting─► Open (ticket created)
        Open ────alarm resolved/acknowledged────────────────► Closed (ticket → complete + note)
        Open ────ticket closed in Autotask──────────────────► Closed (alarm resolved in VSPC)
        Open ────newer activation, still alerting───────────► Open (note added)
        Closed/Cancelled ──newer alerting activation────────► Pending (fresh cycle, new ticket)
        any op failure ─────────────────────────────────────► Error (10-min backoff, then
                                                               ResumeOpen if ticket exists,
                                                               else RestartPending)
```

Decisions live in `TicketFlow.Evaluate` (pure, unit-tested); I/O lives in `TicketSyncService`.
Sweeps use `GET /alarms/active?filter=[{"property":"lastActivation.time","operation":"greaterThan",…}]`
with a 10-minute overlap and an `EnabledAt` floor. Ticket creation re-fetches the single alarm first
so a resolve during the delay window always wins.

## Billing reconciliation

Per company (mapped + contract selected), per enabled service:

1. Usage window = `BillingPeriod.CurrentWindow(anchorDay, today)` (≤31 days).
2. `GET /organizations/companies/{uid}/usage?fromDate&toDate` → flattened `UsageSample`s.
3. `desired = ServiceCatalog.ComputeUnits(service, samples)` — LastDay counters take each counter
   type at its own most recent date (summed across locations); SumOverPeriod counters sum all
   samples; byte counters round **up** to GB.
4. `current` = `ContractServiceUnits` row covering today for the contract service (0 if none).
5. `delta = desired − current`; if non-zero, `POST /ContractServiceAdjustments` with
   `unitChange = delta`, `effectiveDate = today`, and either `contractServiceID` or
   `contractID`+`serviceID` (Autotask auto-creates the link).
6. Every decision (including dry runs and errors) is recorded in `billing_adjustments`.

The loop is idempotent — rerunning with unchanged usage produces delta 0 and writes nothing.

## External API surface used

**VSPC 9.2 (REST v3, base `/api/v3`, default port 1280)**
`POST /token` (password/refresh grants) · `GET /users/me` · `POST /users/{uid}/logins/apikey` ·
`GET /organizations/companies` · `POST /organizations/companies` (experimental create) ·
`GET /organizations/companies/{uid}/usage` · `GET /subscriptionPlans` · `GET /alarms/templates` ·
`GET /alarms/active` (+ `/{uid}`) · `POST /alarms/active/{uid}/resolve` ·
Conventions: `{meta,data,errors}` envelope, `limit/offset` paging, JSON `filter=`, `x-client-version`
header, 202 → `asyncActions` polling, 429 `retryAfter`.

**Autotask (REST v1.0, zone base from `zoneInformation`)**
`POST /{Entity}/query` (+ `nextPageUrl` paging) · `GET /{Entity}/{id}` ·
`GET /{Entity}/entityInformation/fields` (picklists, cached 24 h) ·
Entities: `Companies`, `Tickets` (create/PATCH), `TicketNotes`, `Contracts`, `Services` (create),
`ContractServices`, `ContractServiceAdjustments` (create-only), `ContractServiceUnits` (read-only),
`BillingCodes`. Headers: `UserName`, `Secret`, `ApiIntegrationCode`. Writes use exact field-name
dictionaries (`companyID`, `queueID`, …) to avoid casing ambiguity; concurrency capped at 2.

## Design decisions

- **Poll, don't push** — VSPC 9.2's API has no webhooks (verified against the full OpenAPI spec),
  so alarms are swept with time filters and overlap instead.
- **Reconcile, don't accumulate** — billing writes the delta between measured and currently billed
  units, making syncs idempotent and self-healing after missed runs.
- **Instance-specific integers are never hard-coded** — Autotask statuses/priorities/queues/period
  types are picked from live picklists in the UI; TicketNotes noteType/publish defaults are resolved
  from metadata at runtime and a failed note never fails the ticket operation.
- **Pure decision cores** (`TicketFlow`, `ServiceCatalog`, `BillingPeriod`, `NameMatcher`) are
  separated from I/O so the behavior that matters is unit-tested without live systems.
- **Single-file SQLite + DPAPI** keeps deployment to one folder on the VSPC server with no
  external dependencies.
