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

## Modelling conventions

- Surrogate keys `<table>_key` (`GENERATED ALWAYS AS IDENTITY`); the source
  Oracle id is kept as a UNIQUE natural key so loads are idempotent
  (`INSERT … ON CONFLICT (<source>_id) DO UPDATE`).
- Every row carries `dw_loaded_at` for lineage.
- Dates join to `dim_date` on an `int` `YYYYMMDD` key.
- DDL is idempotent (`IF NOT EXISTS`) and safe to re-run.

## Schema files

| File | Contents |
|------|----------|
| `sql/001_dw_core_and_leasing.sql` | `dw` schema, `etl_run_log`, `dim_date` (seeded 2015–2035), `dim_project/building/unit/customer`, `fact_lease` (grain = one reservation). |

Pilot subject area is **Leasing** (`fact_lease`), fed from `PM_RESERVATIONS`
enriched via the same joins the app's `PM_LEASE_WS_VM` uses (customer, project,
building, units, dates, rent, status, creator). Finance / calls / inventory
marts follow the same pattern.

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
