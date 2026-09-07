-- ============================================================================
-- Alkanzi ERP data warehouse — schema `dw`.
--
-- An analytical star schema kept SEPARATE from the transactional/app tables so
-- heavy reporting never contends with the live application. It is loaded on a
-- schedule by the .NET ETL job (apps/Alkanzi.Erp.Dw.Etl) from the Oracle
-- Flexion ERP (the operational source of truth).
--
-- Conventions:
--   * Surrogate keys: <table>_key, GENERATED ALWAYS AS IDENTITY.
--   * Natural/business key: the source Oracle id, kept UNIQUE for idempotent
--     upserts (ON CONFLICT (<source>_id)).
--   * dw_loaded_at on every row for lineage / incremental debugging.
--   * Dates join to dim_date on an int YYYYMMDD key.
--   * Idempotent DDL (IF NOT EXISTS) so it can be re-run safely.
--
-- Target: PostgreSQL 18, database `alkanzi_erp`.
-- Pilot subject area: Leasing (fact_lease). More marts (finance, calls,
-- inventory) follow the same pattern.
-- ============================================================================

CREATE SCHEMA IF NOT EXISTS dw;

-- ---------------------------------------------------------------------------
-- ETL run log — one row per job run; drives incremental loads via `watermark`.
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.etl_run_log (
    run_id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    job_name     text        NOT NULL,
    started_at   timestamptz NOT NULL DEFAULT now(),
    finished_at  timestamptz,
    status       text        NOT NULL DEFAULT 'RUNNING',   -- RUNNING | SUCCESS | FAILED
    rows_loaded  bigint      NOT NULL DEFAULT 0,
    watermark    timestamptz,                              -- max source change captured this run
    message      text
);

-- ---------------------------------------------------------------------------
-- Date dimension. Populated once for a wide range by the ETL (or seeded here).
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
-- Dimensions (source id kept as the natural key for idempotent upserts).
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.dim_project (
    project_key  int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    project_id   int  NOT NULL UNIQUE,       -- PM_PROJECT_MASTER.ID
    name         text,
    location     text,
    dw_loaded_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS dw.dim_building (
    building_key int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    building_id  int  NOT NULL UNIQUE,       -- PM_BUILDING_MASTER.ID
    name         text,
    code         text,
    project_id   int,                        -- source project id (for lineage)
    project_key  int REFERENCES dw.dim_project(project_key),
    dw_loaded_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS dw.dim_unit (
    unit_key     int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    unit_id      int  NOT NULL UNIQUE,       -- PM_UNIT_MASTER.ID
    code         text,
    building_id  int,
    building_key int REFERENCES dw.dim_building(building_key),
    unit_type    text,
    floor        text,
    area_sqft    numeric(18,2),
    dw_loaded_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS dw.dim_customer (
    customer_key int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    customer_id  int  NOT NULL UNIQUE,       -- FM_CUSTOMER_MASTER.ID
    name         text,
    display_name text,
    dw_loaded_at timestamptz NOT NULL DEFAULT now()
);

-- ---------------------------------------------------------------------------
-- Fact: one row per lease (PM_RESERVATIONS). Additive measures + FKs to dims;
-- statuses kept as degenerate attributes for the pilot (promote to junk/SCD
-- dimensions later if needed).
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.fact_lease (
    lease_key            bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    reservation_id       int NOT NULL UNIQUE,          -- PM_RESERVATIONS.ID (natural key)
    doc_num              text,
    short_name           text,
    -- dimension keys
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
    dw_loaded_at         timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_fact_lease_project  ON dw.fact_lease (project_key);
CREATE INDEX IF NOT EXISTS ix_fact_lease_building ON dw.fact_lease (building_key);
CREATE INDEX IF NOT EXISTS ix_fact_lease_customer ON dw.fact_lease (customer_key);
CREATE INDEX IF NOT EXISTS ix_fact_lease_startdt  ON dw.fact_lease (start_date_key);
CREATE INDEX IF NOT EXISTS ix_fact_lease_docstat  ON dw.fact_lease (doc_status);
