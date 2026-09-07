# Alkanzi ERP Data Warehouse (`dw` schema)

A PostgreSQL analytical warehouse serving **dashboards/KPIs, ad-hoc reporting,
and ML/forecasting**. It is a star schema in a dedicated `dw` schema inside the
`alkanzi_erp` database, kept separate from the transactional/app tables so heavy
reporting never contends with the live application.

## Architecture

```
Oracle Flexion ERP  ──►  .NET ETL job  ──►  Postgres  alkanzi_erp.dw  ──►  API / dashboards / reports / ML
 (source of truth)       (scheduled)         (star schema)
```

- **Source:** Oracle Flexion ERP (`FAKHRUDDINERP`) — the operational system.
- **Load:** a scheduled .NET/SQL job (`apps/Alkanzi.Erp.Dw.Etl`, to be added)
  that extracts from Oracle and upserts into `dw`. Full refresh first; then
  incremental by a `CREATED_AT/UPDATED_AT` watermark stored in `dw.etl_run_log`.
- **Serve:** the Alkanzi API exposes analytical endpoints over `dw` (clients go
  through the API, never straight to the DB).

## Multi-source / multi-company

The group runs several businesses in **separate Oracle databases** — Fakhruddin
Properties, Fakhruddin General Trading (FGT) and Sterling Perfumes. Source ids are
unique only *within* a database and collide across them (company id `1` exists in
all three; org id `1` in both Trading and Sterling). So a bare source id can't be a
warehouse key. Every dimension/fact carries a **`source_system`** code
(`PROPERTIES | TRADING | STERLING`), assigned by the ETL per source DB, and its
natural key is composite: `(source_system, <source>_id)`.

Everything lands in **one** `dw` (never a schema/warehouse per company) so the group
reports as a whole. The tenant hierarchy is:

```
source_system (which DB) ─► dim_organization (ORG_ID) ─► dim_company (COMP_ID) ─► entities
```

`source_system` and organization are **not** the same — org ids collide across DBs,
so the explicit source code is still needed. Every fact carries `company_key`, so any
measure rolls up by company → organization → whole group. Different businesses are
different **facts** (leasing vs sales/purchase/inventory), sharing conformed dims;
Trading and Sterling share the same sales/purchase/inventory facts, differing only by
`company_key`.

## Modelling conventions

- Surrogate keys `<table>_key` (`GENERATED ALWAYS AS IDENTITY`) — facts join on these,
  so cross-database source-id collisions never surface.
- Natural/business key is `(source_system, <source>_id)`, kept UNIQUE for idempotent
  loads (`INSERT … ON CONFLICT (source_system, <source>_id) DO UPDATE`).
- Every row carries `dw_loaded_at` for lineage.
- Dates join to `dim_date` on an `int` `YYYYMMDD` key (`dim_date` is source-agnostic).
- DDL is idempotent (`IF NOT EXISTS`) and safe to re-run.

## Schema files

| File | Contents |
|------|----------|
| `sql/001_dw_core_and_leasing.sql` | `dw` schema, `etl_run_log`, `dim_date` (seeded 2015–2035), tenant dims `dim_organization` / `dim_currency` / `dim_company` / `dim_branch`, per-business dims `dim_project/building/unit/customer`, `fact_lease` (grain = one reservation). Master dims are SCD Type 2; all source-scoped by `source_system`. |
| `sql/002_dw_invoices.sql` | Invoices mart: new SCD2 dims `dim_item` / `dim_vendor` / `dim_invoice_type`, and line-grain facts `fact_sales_invoice_line` (AR) + `fact_purchase_invoice_line` (AP). Dual-currency measures (`_doc` + `_base`) for cross-company totals. |

Pilot subject area is **Leasing** (`fact_lease`, `PROPERTIES`), fed from
`PM_RESERVATIONS` enriched via the same joins the app's `PM_LEASE_WS_VM` uses
(company, customer, project, building, units, dates, rent, status, creator). Trading
sales/purchase/inventory (FGT + Sterling), finance and calls marts follow the same
pattern — same conformed dims, `company_key` on every fact.

## Deploy the schema

The warehouse targets the **local PostgreSQL 18** on `localhost:5432`, database
`alkanzi_erp`. A password must be configured first (the current connection
string has none):

```bash
# psql (adjust the password)
set PGPASSWORD=<postgres password>
"C:\Program Files\PostgreSQL\18\bin\psql.exe" -h localhost -p 5432 -U postgres -d alkanzi_erp -f warehouse\sql\001_dw_core_and_leasing.sql
```

Then point the app / ETL at it via `ConnectionStrings:Postgres` (add
`Password=…`) or the `ALKANZI_POSTGRES_CONNECTION` environment variable.

## Next steps

1. Add `apps/Alkanzi.Erp.Dw.Etl` — a .NET worker: extract from Oracle (reusing
   `Alkanzi.ErpServices`), upsert dims then `fact_lease` via Npgsql, log to
   `dw.etl_run_log`. Schedule via Windows Task Scheduler (or a `BackgroundService`
   timer / hosted cron).
2. Add read-only analytical endpoints on the API over `dw`.
3. Add further marts (finance, calls, inventory) using the same conventions.
