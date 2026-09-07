-- ============================================================================
-- Alkanzi ERP data warehouse — schema `dw`.
--
-- An analytical star schema kept SEPARATE from the transactional/app tables so
-- heavy reporting never contends with the live application. It is loaded on a
-- schedule by the .NET ETL job (apps/Alkanzi.Erp.Dw.Etl) from the Oracle
-- Flexion ERPs (the operational sources of truth).
--
-- MULTI-SOURCE / MULTI-COMPANY:
--   The group runs several businesses in SEPARATE Oracle databases — Fakhruddin
--   Properties, Fakhruddin General Trading (FGT), Sterling Perfumes. Their source
--   ids are unique only WITHIN a database and collide across them. So every
--   dimension/fact carries a `source_system` code (PROPERTIES | TRADING | STERLING),
--   assigned by the ETL, and the business key is (source_system, <source>_id).
--   Surrogate `<table>_key` values (identity) are globally unique inside `dw`.
--
-- SLOWLY-CHANGING DIMENSIONS (SCD TYPE 2):
--   The tenant/reference dims (dim_organization, dim_currency, dim_company,
--   dim_branch) keep HISTORY. Each version is its own row with:
--     valid_from / valid_to (null = open) / is_current (boolean).
--   On a source change the ETL expires the current row (is_current=false,
--   valid_to=now) and inserts a NEW current version; on a source delete it just
--   expires the current row (kept for history — never hard-deleted, so facts that
--   reference an old version stay valid). A partial unique index enforces exactly
--   one CURRENT version per business key; facts join to the current version's key.
--   All master dims (organization, currency, company, branch, project, building,
--   unit, customer) use this SCD2 shape.
--
-- Conventions:
--   * Surrogate keys: <table>_key, GENERATED ALWAYS AS IDENTITY (facts join on these).
--   * dw_loaded_at on every row for lineage; SCD2 dims add valid_from/valid_to/is_current.
--   * Dates join to dim_date on an int YYYYMMDD key (dim_date is source-agnostic).
--   * Idempotent DDL (IF NOT EXISTS) so it can be re-run safely.
--
-- Tenant hierarchy: source_system → dim_organization (ORG_ID) → dim_company (COMP_ID)
--                   → dim_branch (FM_DIVISION); dim_company also → dim_currency.
--
-- Target: PostgreSQL 18, database `alkanzi_erp`. Pilot subject area: Leasing.
-- ============================================================================

CREATE SCHEMA IF NOT EXISTS dw;

-- ---------------------------------------------------------------------------
-- ETL run log — one row per job run; drives incremental loads via `watermark`.
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.etl_run_log (
    run_id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    job_name     text        NOT NULL,
    source_system text,                                     -- which source DB this run loaded
    started_at   timestamptz NOT NULL DEFAULT now(),
    finished_at  timestamptz,
    status       text        NOT NULL DEFAULT 'RUNNING',   -- RUNNING | SUCCESS | FAILED
    rows_loaded  bigint      NOT NULL DEFAULT 0,
    watermark    timestamptz,                              -- max source change captured this run
    message      text
);

-- ---------------------------------------------------------------------------
-- Date dimension — source-agnostic (shared by every source system).
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.dim_date (
    date_key    int  PRIMARY KEY,           -- YYYYMMDD
    date        date NOT NULL UNIQUE,
    year        int  NOT NULL,
    quarter     int  NOT NULL,
    month       int  NOT NULL,
    month_name  text NOT NULL,
    week        int  NOT NULL,
    day         int  NOT NULL,
    day_of_week int  NOT NULL,              -- 1 = Monday .. 7 = Sunday (ISO)
    day_name    text NOT NULL,
    is_weekend  boolean NOT NULL
);

-- Seed dim_date for 2015-01-01 .. 2035-12-31 (safe to re-run).
INSERT INTO dw.dim_date (date_key, date, year, quarter, month, month_name,
                         week, day, day_of_week, day_name, is_weekend)
SELECT to_char(d, 'YYYYMMDD')::int,
       d::date,
       extract(year   FROM d)::int,
       extract(quarter FROM d)::int,
       extract(month  FROM d)::int,
       to_char(d, 'Mon'),
       extract(week   FROM d)::int,
       extract(day    FROM d)::int,
       extract(isodow FROM d)::int,
       to_char(d, 'Dy'),
       extract(isodow FROM d)::int >= 6
FROM generate_series(date '2015-01-01', date '2035-12-31', interval '1 day') AS g(d)
ON CONFLICT (date_key) DO NOTHING;

-- ---------------------------------------------------------------------------
-- Tenant + reference dimensions (SCD Type 2). Business key (source_system, id)
-- is enforced UNIQUE only for the CURRENT version via a partial index.
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.dim_organization (
    organization_key int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,             -- PROPERTIES | TRADING | STERLING
    org_id        int  NOT NULL,             -- SM_ORGANIZATION_MASTER.ID
    name          text,
    valid_from    timestamptz NOT NULL DEFAULT now(),
    valid_to      timestamptz,               -- null = current/open
    is_current    boolean NOT NULL DEFAULT true,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_organization_current
    ON dw.dim_organization (source_system, org_id) WHERE is_current;

CREATE TABLE IF NOT EXISTS dw.dim_currency (
    currency_key  int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    currency_id   int  NOT NULL,             -- OM_CURRENCY_SETUP.ID
    code          text,                       -- e.g. AED
    name          text,                       -- e.g. DHS
    valid_from    timestamptz NOT NULL DEFAULT now(),
    valid_to      timestamptz,
    is_current    boolean NOT NULL DEFAULT true,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_currency_current
    ON dw.dim_currency (source_system, currency_id) WHERE is_current;

-- Company rolls up to the CURRENT organization + currency version at load time.
CREATE TABLE IF NOT EXISTS dw.dim_company (
    company_key      int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system    text NOT NULL,
    company_id       int  NOT NULL,          -- SM_COMPANY_MASTER.ID
    name             text,
    organization_id  int,                     -- source ORG_ID (lineage)
    organization_key int REFERENCES dw.dim_organization(organization_key),
    currency_id      int,                     -- source CURRENCY_ID (lineage)
    currency_key     int REFERENCES dw.dim_currency(currency_key),
    valid_from       timestamptz NOT NULL DEFAULT now(),
    valid_to         timestamptz,
    is_current       boolean NOT NULL DEFAULT true,
    dw_loaded_at     timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_company_current
    ON dw.dim_company (source_system, company_id) WHERE is_current;

-- Branch (FM_DIVISION) rolls up to the CURRENT company version.
CREATE TABLE IF NOT EXISTS dw.dim_branch (
    branch_key    int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    branch_id     int  NOT NULL,             -- FM_DIVISION.ID
    name          text,
    company_id    int,                        -- source company id (lineage)
    company_key   int REFERENCES dw.dim_company(company_key),
    valid_from    timestamptz NOT NULL DEFAULT now(),
    valid_to      timestamptz,
    is_current    boolean NOT NULL DEFAULT true,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_branch_current
    ON dw.dim_branch (source_system, branch_id) WHERE is_current;

-- ---------------------------------------------------------------------------
-- Per-business dimensions (SCD Type 2, same shape as the tenant dims).
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.dim_project (
    project_key   int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    project_id    int  NOT NULL,               -- PM_PROJECT_MASTER.ID
    name          text,
    location      text,
    valid_from    timestamptz NOT NULL DEFAULT now(),
    valid_to      timestamptz,
    is_current    boolean NOT NULL DEFAULT true,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_project_current
    ON dw.dim_project (source_system, project_id) WHERE is_current;

CREATE TABLE IF NOT EXISTS dw.dim_building (
    building_key  int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    building_id   int  NOT NULL,               -- PM_BUILDING_MASTER.ID
    name          text,
    code          text,
    project_id    int,                          -- source project id (for lineage)
    project_key   int REFERENCES dw.dim_project(project_key),
    valid_from    timestamptz NOT NULL DEFAULT now(),
    valid_to      timestamptz,
    is_current    boolean NOT NULL DEFAULT true,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_building_current
    ON dw.dim_building (source_system, building_id) WHERE is_current;

CREATE TABLE IF NOT EXISTS dw.dim_unit (
    unit_key      int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    unit_id       int  NOT NULL,               -- PM_UNIT_MASTER.ID
    code          text,
    building_id   int,
    building_key  int REFERENCES dw.dim_building(building_key),
    unit_type     text,
    floor         text,
    area_sqft     numeric(18,2),
    valid_from    timestamptz NOT NULL DEFAULT now(),
    valid_to      timestamptz,
    is_current    boolean NOT NULL DEFAULT true,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_unit_current
    ON dw.dim_unit (source_system, unit_id) WHERE is_current;

CREATE TABLE IF NOT EXISTS dw.dim_customer (
    customer_key  int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    customer_id   int  NOT NULL,               -- FM_CUSTOMER_MASTER.ID
    name          text,
    display_name  text,
    valid_from    timestamptz NOT NULL DEFAULT now(),
    valid_to      timestamptz,
    is_current    boolean NOT NULL DEFAULT true,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_customer_current
    ON dw.dim_customer (source_system, customer_id) WHERE is_current;

-- ---------------------------------------------------------------------------
-- Fact: one row per lease (PM_RESERVATIONS, PROPERTIES). FKs point to the dim
-- versions current at load time; statuses kept as degenerate attributes.
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.fact_lease (
    lease_key            bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system        text NOT NULL,                -- PROPERTIES (this mart)
    reservation_id       int  NOT NULL,                -- PM_RESERVATIONS.ID (natural key, per source)
    doc_num              text,
    short_name           text,
    -- dimension keys
    company_key          int REFERENCES dw.dim_company(company_key),
    project_key          int REFERENCES dw.dim_project(project_key),
    building_key         int REFERENCES dw.dim_building(building_key),
    customer_key         int REFERENCES dw.dim_customer(customer_key),
    start_date_key       int REFERENCES dw.dim_date(date_key),
    end_date_key         int REFERENCES dw.dim_date(date_key),
    actual_end_date_key  int REFERENCES dw.dim_date(date_key),
    doc_date_key         int REFERENCES dw.dim_date(date_key),
    -- measures
    unit_count           int,
    annual_rent_per_room numeric(18,2),
    net_amount           numeric(18,2),
    days_leased          int,                          -- start .. actual end (or end)
    -- degenerate attributes
    lease_category       text,
    approve_status       int,
    status_name          text,
    doc_status           text,
    is_closed            boolean,
    -- audit / lineage
    created_by           int,
    created_by_name      text,
    created_at           timestamptz,
    dw_loaded_at         timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_fact_lease UNIQUE (source_system, reservation_id)
);

CREATE INDEX IF NOT EXISTS ix_fact_lease_company  ON dw.fact_lease (company_key);
CREATE INDEX IF NOT EXISTS ix_fact_lease_project  ON dw.fact_lease (project_key);
CREATE INDEX IF NOT EXISTS ix_fact_lease_building ON dw.fact_lease (building_key);
CREATE INDEX IF NOT EXISTS ix_fact_lease_customer ON dw.fact_lease (customer_key);
CREATE INDEX IF NOT EXISTS ix_fact_lease_startdt  ON dw.fact_lease (start_date_key);
CREATE INDEX IF NOT EXISTS ix_fact_lease_docstat  ON dw.fact_lease (doc_status);
