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
--   ids are unique only WITHIN a database and collide across them (e.g. company
--   ID 1 exists in all three; org id 1 in both Trading and Sterling). So a bare
--   source id is NOT a valid warehouse key. Every dimension/fact therefore carries
--   a `source_system` code (PROPERTIES | TRADING | STERLING), assigned by the ETL
--   per source DB, and its natural key is COMPOSITE: (source_system, <source>_id).
--   Surrogate `<table>_key` values (identity) are globally unique inside `dw`, so
--   facts join on those and the source-id collisions never surface.
--
-- Conventions:
--   * Surrogate keys: <table>_key, GENERATED ALWAYS AS IDENTITY (facts join on these).
--   * Natural/business key: (source_system, <source>_id), kept UNIQUE for idempotent
--     upserts (ON CONFLICT (source_system, <source>_id) DO UPDATE).
--   * dw_loaded_at on every row for lineage / incremental debugging.
--   * Dates join to dim_date on an int YYYYMMDD key (dim_date is source-agnostic).
--   * Idempotent DDL (IF NOT EXISTS) so it can be re-run safely.
--
-- Tenant hierarchy: source_system (which DB) ─► dim_organization (ORG_ID)
--                   ─► dim_company (COMP_ID) ─► the per-business entities.
--   NOTE: source_system and organization are NOT the same — org ids collide across
--   DBs, so the explicit source code is still required to tell the databases apart.
--
-- Target: PostgreSQL 18, database `alkanzi_erp`.
-- Pilot subject area: Leasing (fact_lease, PROPERTIES). More marts (trading
-- sales/purchase/inventory for FGT + Sterling, finance, calls) follow the same
-- pattern — same conformed dims, company_key on every fact.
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
-- Tenant dimensions. Natural key is (source_system, <source>_id) because ids
-- collide across the source databases. dim_company rolls up to dim_organization.
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.dim_organization (
    organization_key int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system    text NOT NULL,             -- PROPERTIES | TRADING | STERLING
    org_id           int  NOT NULL,             -- <source>.ORG_ID (unique only within its DB)
    name             text,
    dw_loaded_at     timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_dim_organization UNIQUE (source_system, org_id)
);

-- Currency dimension (conformed). Companies and the trading sales/purchase facts
-- reference it (e.g. FGT companies are DHS, Fakhruddin Oman is OMR). Natural key
-- (source_system, currency_id); conform to ISO codes later if cross-source
-- reporting needs a single "AED" row shared by all sources.
CREATE TABLE IF NOT EXISTS dw.dim_currency (
    currency_key  int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    currency_id   int  NOT NULL,               -- source CURRENCY_ID (per DB)
    code          text,                         -- short code, e.g. DHS / OMR (CURRENCY_NAME)
    name          text,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_dim_currency UNIQUE (source_system, currency_id)
);

-- NOTE: assumes SM_COMPANY_MASTER.ID is a single-column PK (unique across the
-- whole source DB). If a company id is only unique within an organization, extend
-- the natural key to (source_system, org_id, company_id).
CREATE TABLE IF NOT EXISTS dw.dim_company (
    company_key      int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system    text NOT NULL,             -- PROPERTIES | TRADING | STERLING
    company_id       int  NOT NULL,             -- SM_COMPANY_MASTER.ID (unique only within its DB)
    name             text,
    organization_id  int,                        -- source ORG_ID (lineage)
    organization_key int REFERENCES dw.dim_organization(organization_key),
    currency_id      int,                        -- source CURRENCY_ID (lineage)
    currency_key     int REFERENCES dw.dim_currency(currency_key),
    dw_loaded_at     timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_dim_company UNIQUE (source_system, company_id)
);

-- Branch dimension. A branch belongs to a company (companies carry TOTAL_BRANCHES;
-- FGT itself has 8). Natural key (source_system, branch_id); rolls up to dim_company.
CREATE TABLE IF NOT EXISTS dw.dim_branch (
    branch_key    int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    branch_id     int  NOT NULL,               -- SM_BRANCH_MASTER.ID (per source)
    name          text,
    company_id    int,                          -- source company id (lineage)
    company_key   int REFERENCES dw.dim_company(company_key),
    dw_loaded_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_dim_branch UNIQUE (source_system, branch_id)
);

-- ---------------------------------------------------------------------------
-- Per-business dimensions (source id + source_system as the composite natural key).
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.dim_project (
    project_key   int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    project_id    int  NOT NULL,               -- PM_PROJECT_MASTER.ID
    name          text,
    location      text,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_dim_project UNIQUE (source_system, project_id)
);

CREATE TABLE IF NOT EXISTS dw.dim_building (
    building_key  int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    building_id   int  NOT NULL,               -- PM_BUILDING_MASTER.ID
    name          text,
    code          text,
    project_id    int,                          -- source project id (for lineage)
    project_key   int REFERENCES dw.dim_project(project_key),
    dw_loaded_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_dim_building UNIQUE (source_system, building_id)
);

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
    dw_loaded_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_dim_unit UNIQUE (source_system, unit_id)
);

CREATE TABLE IF NOT EXISTS dw.dim_customer (
    customer_key  int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    customer_id   int  NOT NULL,               -- FM_CUSTOMER_MASTER.ID
    name          text,
    display_name  text,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_dim_customer UNIQUE (source_system, customer_id)
);

-- ---------------------------------------------------------------------------
-- Fact: one row per lease (PM_RESERVATIONS, PROPERTIES). Additive measures + FKs
-- to dims (incl. company_key so leases roll up by company / organization / group);
-- statuses kept as degenerate attributes for the pilot (promote to junk/SCD
-- dimensions later if needed).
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
