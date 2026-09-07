-- ============================================================================
-- Alkanzi ERP data warehouse — Invoices mart (schema `dw`).
--
-- Grain: ONE INVOICE LINE. Two facts, one per business process, sharing the
-- conformed dims from 001 (date, company, branch, currency, customer):
--   * fact_sales_invoice_line     — customer / AR invoices (uses dim_customer)
--   * fact_purchase_invoice_line  — vendor / AP invoices  (uses dim_vendor)
--
-- New SCD Type 2 dims added here: dim_item, dim_vendor, dim_invoice_type
-- (same shape as the 001 dims — valid_from/valid_to/is_current + a partial
-- unique index on the CURRENT version).
--
-- MULTI-CURRENCY (all companies): every money measure is stored twice — in the
-- invoice's DOCUMENT currency (_doc) and in the group BASE currency (_base, e.g.
-- AED) using `exchange_rate` — so group-wide totals sum correctly across AED/OMR
-- companies. Non-additive `unit_price` is document-currency only.
--
-- Invoice-level identifiers (invoice_no, line_no) are DEGENERATE dimensions on
-- the fact. Invoice-level money that would double-count across lines (paid,
-- balance) is NOT stored here — it belongs in a header-grain fact / payments mart.
--
-- Idempotent DDL (IF NOT EXISTS). Requires 001_dw_core_and_leasing.sql first.
-- ============================================================================

-- ---------------------------------------------------------------------------
-- New conformed dimensions (SCD Type 2).
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.dim_item (
    item_key      int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    item_id       int  NOT NULL,             -- source item master id
    code          text,
    name          text,
    category      text,
    uom           text,                       -- unit of measure
    valid_from    timestamptz NOT NULL DEFAULT now(),
    valid_to      timestamptz,
    is_current    boolean NOT NULL DEFAULT true,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_item_current
    ON dw.dim_item (source_system, item_id) WHERE is_current;

CREATE TABLE IF NOT EXISTS dw.dim_vendor (
    vendor_key    int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system text NOT NULL,
    vendor_id     int  NOT NULL,             -- FM_SUPPLIER_MASTER.ID
    name          text,
    display_name  text,
    valid_from    timestamptz NOT NULL DEFAULT now(),
    valid_to      timestamptz,
    is_current    boolean NOT NULL DEFAULT true,
    dw_loaded_at  timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_vendor_current
    ON dw.dim_vendor (source_system, vendor_id) WHERE is_current;

CREATE TABLE IF NOT EXISTS dw.dim_invoice_type (
    invoice_type_key int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system    text NOT NULL,
    invoice_type_id  int  NOT NULL,          -- e.g. PM_INVOICE_TYPES.ID
    name             text,
    direction        text,                    -- SALES | PURCHASE (or category)
    valid_from       timestamptz NOT NULL DEFAULT now(),
    valid_to         timestamptz,
    is_current       boolean NOT NULL DEFAULT true,
    dw_loaded_at     timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_dim_invoice_type_current
    ON dw.dim_invoice_type (source_system, invoice_type_id) WHERE is_current;

-- ---------------------------------------------------------------------------
-- Fact: sales (AR) invoice line — one row per line of a customer invoice.
-- FKs point to the dim versions current at load time.
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.fact_sales_invoice_line (
    sales_invoice_line_key bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system     text NOT NULL,
    -- degenerate dimensions
    invoice_id        int  NOT NULL,          -- source invoice header id
    invoice_no        text,
    line_no           int  NOT NULL,
    -- dimension keys
    company_key       int REFERENCES dw.dim_company(company_key),
    branch_key        int REFERENCES dw.dim_branch(branch_key),
    customer_key      int REFERENCES dw.dim_customer(customer_key),
    item_key          int REFERENCES dw.dim_item(item_key),
    invoice_type_key  int REFERENCES dw.dim_invoice_type(invoice_type_key),
    currency_key      int REFERENCES dw.dim_currency(currency_key),
    invoice_date_key  int REFERENCES dw.dim_date(date_key),
    due_date_key      int REFERENCES dw.dim_date(date_key),
    -- measures — document currency
    quantity          numeric(18,4),
    unit_price        numeric(18,4),          -- non-additive (avg), doc currency
    gross_amount      numeric(18,2),
    discount_amount   numeric(18,2),
    tax_amount        numeric(18,2),
    net_amount        numeric(18,2),
    -- measures — group base currency (for cross-company totals)
    exchange_rate     numeric(18,8),          -- doc -> base at invoice date
    gross_amount_base numeric(18,2),
    discount_amount_base numeric(18,2),
    tax_amount_base   numeric(18,2),
    net_amount_base   numeric(18,2),
    dw_loaded_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_fact_sales_invoice_line UNIQUE (source_system, invoice_id, line_no)
);
CREATE INDEX IF NOT EXISTS ix_fsil_company  ON dw.fact_sales_invoice_line (company_key);
CREATE INDEX IF NOT EXISTS ix_fsil_customer ON dw.fact_sales_invoice_line (customer_key);
CREATE INDEX IF NOT EXISTS ix_fsil_item     ON dw.fact_sales_invoice_line (item_key);
CREATE INDEX IF NOT EXISTS ix_fsil_date     ON dw.fact_sales_invoice_line (invoice_date_key);

-- ---------------------------------------------------------------------------
-- Fact: purchase (AP) invoice line — one row per line of a vendor invoice.
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS dw.fact_purchase_invoice_line (
    purchase_invoice_line_key bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source_system     text NOT NULL,
    -- degenerate dimensions
    invoice_id        int  NOT NULL,
    invoice_no        text,
    line_no           int  NOT NULL,
    -- dimension keys
    company_key       int REFERENCES dw.dim_company(company_key),
    branch_key        int REFERENCES dw.dim_branch(branch_key),
    vendor_key        int REFERENCES dw.dim_vendor(vendor_key),
    item_key          int REFERENCES dw.dim_item(item_key),
    invoice_type_key  int REFERENCES dw.dim_invoice_type(invoice_type_key),
    currency_key      int REFERENCES dw.dim_currency(currency_key),
    invoice_date_key  int REFERENCES dw.dim_date(date_key),
    due_date_key      int REFERENCES dw.dim_date(date_key),
    -- measures — document currency
    quantity          numeric(18,4),
    unit_price        numeric(18,4),
    gross_amount      numeric(18,2),
    discount_amount   numeric(18,2),
    tax_amount        numeric(18,2),
    net_amount        numeric(18,2),
    -- measures — group base currency
    exchange_rate     numeric(18,8),
    gross_amount_base numeric(18,2),
    discount_amount_base numeric(18,2),
    tax_amount_base   numeric(18,2),
    net_amount_base   numeric(18,2),
    dw_loaded_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_fact_purchase_invoice_line UNIQUE (source_system, invoice_id, line_no)
);
CREATE INDEX IF NOT EXISTS ix_fpil_company ON dw.fact_purchase_invoice_line (company_key);
CREATE INDEX IF NOT EXISTS ix_fpil_vendor  ON dw.fact_purchase_invoice_line (vendor_key);
CREATE INDEX IF NOT EXISTS ix_fpil_item    ON dw.fact_purchase_invoice_line (item_key);
CREATE INDEX IF NOT EXISTS ix_fpil_date    ON dw.fact_purchase_invoice_line (invoice_date_key);
