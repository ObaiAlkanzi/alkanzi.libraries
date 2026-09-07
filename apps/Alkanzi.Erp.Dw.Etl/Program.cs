// ============================================================================
// Alkanzi ERP Data Warehouse — ETL (dimension load).
//
// For each configured source database it opens Oracle and UPSERTS the tenant +
// reference dimensions into the Postgres `dw` star schema, stamping every row with
// the source's `source_system` code so ids from different DBs never collide.
// Each source's run is logged to dw.etl_run_log.
//
// Load order matters (facts/rows resolve the dims they reference):
//   organizations → currencies → companies (resolve org + currency keys)
//   → branches (resolve company key). Facts (fact_lease, …) come next.
//
// Config (appsettings.json + user secrets + ALKANZI_ env vars):
//   Warehouse:Postgres   — Npgsql connection to alkanzi_erp (password via secrets).
//   Sources[]            — { SourceSystem, Oracle, OrgIds? } per source DB.
//     OrgIds (optional)  — restrict companies/branches to these organization ids
//                          (e.g. [21] = Fakhruddin Properties Group). Organizations
//                          and currencies always load in full (reference data).
// Run:  dotnet run --project apps/Alkanzi.Erp.Dw.Etl
// ============================================================================
using Microsoft.Extensions.Configuration;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

var config = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .AddUserSecrets(typeof(Program).Assembly, optional: true)
    .AddEnvironmentVariables("ALKANZI_")
    .Build();

var pgConn = config["Warehouse:Postgres"]
    ?? throw new InvalidOperationException("Missing Warehouse:Postgres connection string.");

var sources = config.GetSection("Sources").Get<List<SourceConfig>>() ?? [];
if (sources.Count == 0) { Console.WriteLine("No sources configured — nothing to load."); return; }

await using var pg = new NpgsqlDataSourceBuilder(pgConn).Build();

foreach (var src in sources)
{
    if (string.IsNullOrWhiteSpace(src.SourceSystem) || string.IsNullOrWhiteSpace(src.Oracle))
    {
        Console.WriteLine($"Skipping a source with missing SourceSystem/Oracle."); continue;
    }
    Console.WriteLine($"== {src.SourceSystem} ==");
    long runId = await StartRun(pg, src.SourceSystem);
    int rows = 0;
    try
    {
        await using var ora = new OracleConnection(src.Oracle);
        await ora.OpenAsync();
        rows += await LoadOrganizations(pg, ora, src.SourceSystem);
        rows += await LoadCurrencies(pg, ora, src.SourceSystem);
        rows += await LoadCompanies(pg, ora, src.SourceSystem, src.OrgIds);
        rows += await LoadBranches(pg, ora, src.SourceSystem, src.OrgIds);
        await FinishRun(pg, runId, "SUCCESS", rows, null);
        Console.WriteLine($"   {src.SourceSystem}: {rows} rows loaded.");
    }
    catch (Exception ex)
    {
        await FinishRun(pg, runId, "FAILED", rows, ex.Message);
        Console.WriteLine($"   {src.SourceSystem}: FAILED — {ex.Message}");
    }
}

// Build an " ... IN (:o0, :o1)" clause for an optional org filter, plus its binds.
static (string clause, int[] ids) OrgIn(int[]? orgIds)
    => (orgIds is { Length: > 0 } ? " IN (" + string.Join(", ", orgIds.Select((_, i) => ":o" + i)) + ")" : "", orgIds ?? []);
static void BindOrgs(OracleCommand cmd, int[] ids)
{
    for (int i = 0; i < ids.Length; i++) cmd.Parameters.Add(new OracleParameter("o" + i, ids[i]));
}

// ---- dim_organization (all orgs — reference data) -------------------------
static async Task<int> LoadOrganizations(NpgsqlDataSource pg, OracleConnection ora, string ss)
{
    const string extract = "SELECT ID, NAME FROM SM_ORGANIZATION_MASTER WHERE IS_DELETED = 0";
    const string upsert = """
        INSERT INTO dw.dim_organization (source_system, org_id, name)
        VALUES (@ss, @id, @name)
        ON CONFLICT (source_system, org_id)
        DO UPDATE SET name = EXCLUDED.name, dw_loaded_at = now();
        """;
    int n = 0;
    using var cmd = new OracleCommand(extract, ora) { BindByName = true };
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        await using var up = pg.CreateCommand(upsert);
        up.Parameters.AddWithValue("ss", ss);
        up.Parameters.AddWithValue("id", Convert.ToInt32(r["ID"]));
        up.Parameters.AddWithValue("name", r["NAME"] as object ?? DBNull.Value);
        await up.ExecuteNonQueryAsync();
        n++;
    }
    Console.WriteLine($"   dim_organization: {n}");
    return n;
}

// ---- dim_currency (all currencies — reference data) -----------------------
static async Task<int> LoadCurrencies(NpgsqlDataSource pg, OracleConnection ora, string ss)
{
    const string extract = "SELECT ID, CODE, NAME FROM OM_CURRENCY_SETUP";
    const string upsert = """
        INSERT INTO dw.dim_currency (source_system, currency_id, code, name)
        VALUES (@ss, @id, @code, @name)
        ON CONFLICT (source_system, currency_id)
        DO UPDATE SET code = EXCLUDED.code, name = EXCLUDED.name, dw_loaded_at = now();
        """;
    int n = 0;
    using var cmd = new OracleCommand(extract, ora) { BindByName = true };
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        await using var up = pg.CreateCommand(upsert);
        up.Parameters.AddWithValue("ss", ss);
        up.Parameters.AddWithValue("id", Convert.ToInt32(r["ID"]));
        up.Parameters.AddWithValue("code", r["CODE"] as object ?? DBNull.Value);
        up.Parameters.AddWithValue("name", r["NAME"] as object ?? DBNull.Value);
        await up.ExecuteNonQueryAsync();
        n++;
    }
    Console.WriteLine($"   dim_currency: {n}");
    return n;
}

// ---- dim_company (resolves organization_key + currency_key) ---------------
// orgIds (optional) restricts to those organizations only (e.g. [21] = Properties).
static async Task<int> LoadCompanies(NpgsqlDataSource pg, OracleConnection ora, string ss, int[]? orgIds)
{
    var (inClause, ids) = OrgIn(orgIds);
    string extract = "SELECT ID, NAME, ORGANIZATION_ID, CURRENCY_ID FROM SM_COMPANY_MASTER WHERE IS_DELETED = 0"
        + (inClause.Length > 0 ? " AND ORGANIZATION_ID" + inClause : "");
    const string upsert = """
        INSERT INTO dw.dim_company (source_system, company_id, name, organization_id, organization_key, currency_id, currency_key)
        VALUES (@ss, @id, @name, @orgid,
                (SELECT organization_key FROM dw.dim_organization WHERE source_system = @ss AND org_id = @orgid),
                @curid,
                (SELECT currency_key FROM dw.dim_currency WHERE source_system = @ss AND currency_id = @curid))
        ON CONFLICT (source_system, company_id)
        DO UPDATE SET name = EXCLUDED.name,
                      organization_id = EXCLUDED.organization_id,
                      organization_key = EXCLUDED.organization_key,
                      currency_id = EXCLUDED.currency_id,
                      currency_key = EXCLUDED.currency_key,
                      dw_loaded_at = now();
        """;
    int n = 0;
    using var cmd = new OracleCommand(extract, ora) { BindByName = true };
    BindOrgs(cmd, ids);
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        await using var up = pg.CreateCommand(upsert);
        up.Parameters.AddWithValue("ss", ss);
        up.Parameters.AddWithValue("id", Convert.ToInt32(r["ID"]));
        up.Parameters.AddWithValue("name", r["NAME"] as object ?? DBNull.Value);
        up.Parameters.AddWithValue("orgid", r["ORGANIZATION_ID"] is DBNull ? DBNull.Value : Convert.ToInt32(r["ORGANIZATION_ID"]));
        up.Parameters.AddWithValue("curid", r["CURRENCY_ID"] is DBNull ? DBNull.Value : Convert.ToInt32(r["CURRENCY_ID"]));
        await up.ExecuteNonQueryAsync();
        n++;
    }
    Console.WriteLine($"   dim_company: {n}");
    return n;
}

// ---- dim_branch (FM_DIVISION, resolves company_key) -----------------------
// Scoped to the same orgIds as companies (a branch's company must be loaded).
static async Task<int> LoadBranches(NpgsqlDataSource pg, OracleConnection ora, string ss, int[]? orgIds)
{
    var (inClause, ids) = OrgIn(orgIds);
    string extract = "SELECT d.ID, d.NAME, d.COMPANY_ID "
        + "FROM FM_DIVISION d JOIN SM_COMPANY_MASTER c ON c.ID = d.COMPANY_ID "
        + "WHERE NVL(d.IS_DELETED,0) = 0 AND NVL(c.IS_DELETED,0) = 0"
        + (inClause.Length > 0 ? " AND c.ORGANIZATION_ID" + inClause : "");
    const string upsert = """
        INSERT INTO dw.dim_branch (source_system, branch_id, name, company_id, company_key)
        VALUES (@ss, @id, @name, @cid,
                (SELECT company_key FROM dw.dim_company WHERE source_system = @ss AND company_id = @cid))
        ON CONFLICT (source_system, branch_id)
        DO UPDATE SET name = EXCLUDED.name,
                      company_id = EXCLUDED.company_id,
                      company_key = EXCLUDED.company_key,
                      dw_loaded_at = now();
        """;
    int n = 0;
    using var cmd = new OracleCommand(extract, ora) { BindByName = true };
    BindOrgs(cmd, ids);
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        await using var up = pg.CreateCommand(upsert);
        up.Parameters.AddWithValue("ss", ss);
        up.Parameters.AddWithValue("id", Convert.ToInt32(r["ID"]));
        up.Parameters.AddWithValue("name", r["NAME"] as object ?? DBNull.Value);
        up.Parameters.AddWithValue("cid", r["COMPANY_ID"] is DBNull ? DBNull.Value : Convert.ToInt32(r["COMPANY_ID"]));
        await up.ExecuteNonQueryAsync();
        n++;
    }
    Console.WriteLine($"   dim_branch: {n}");
    return n;
}

// ---- etl_run_log ----------------------------------------------------------
static async Task<long> StartRun(NpgsqlDataSource pg, string ss)
{
    await using var cmd = pg.CreateCommand(
        "INSERT INTO dw.etl_run_log (job_name, source_system) VALUES ('dw-etl-dims', @ss) RETURNING run_id;");
    cmd.Parameters.AddWithValue("ss", ss);
    return (long)(await cmd.ExecuteScalarAsync())!;
}

static async Task FinishRun(NpgsqlDataSource pg, long runId, string status, int rows, string? message)
{
    await using var cmd = pg.CreateCommand(
        "UPDATE dw.etl_run_log SET status=@st, rows_loaded=@rows, finished_at=now(), message=@msg WHERE run_id=@id;");
    cmd.Parameters.AddWithValue("st", status);
    cmd.Parameters.AddWithValue("rows", rows);
    cmd.Parameters.AddWithValue("msg", (object?)message ?? DBNull.Value);
    cmd.Parameters.AddWithValue("id", runId);
    await cmd.ExecuteNonQueryAsync();
}

// Config record for one source database.
sealed record SourceConfig
{
    public string SourceSystem { get; init; } = "";
    public string Oracle { get; init; } = "";
    // Optional: restrict companies + branches to these organization ids
    // (e.g. [21] = Fakhruddin Properties Group). Null/empty = all.
    public int[]? OrgIds { get; init; }
}
