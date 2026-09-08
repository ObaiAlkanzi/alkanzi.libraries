// ============================================================================
// Alkanzi ERP Data Warehouse — ETL runner (Extract + orchestration).
//
// This app is the EXTRACT side: for each configured source Oracle DB it reads the
// master rows and hands them to the reusable DwLoader (Alkanzi.Erp.Dw), which owns
// Transform + Load (SCD Type 2 upsert into Postgres `dw`). The same DwLoader can be
// called from the APIs or other apps with rows fetched any other way (e.g. the FGT
// / Sterling HTTP feeds) — this console just happens to extract from Oracle.
//
// Load order: organizations -> currencies -> companies -> branches (FK resolution).
//
// Config (appsettings.json + user secrets + ALKANZI_ env vars):
//   Warehouse:Postgres   — Npgsql connection to alkanzi_erp (password via secrets).
//   Sources[]            — { SourceSystem, Oracle, OrgIds? } per source DB.
// Run:  dotnet run --project apps/Alkanzi.Erp.Dw.Etl
// ============================================================================
using Alkanzi.Erp.Dw;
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
var loader = new DwLoader(pg);

foreach (var src in sources)
{
    if (string.IsNullOrWhiteSpace(src.SourceSystem) || string.IsNullOrWhiteSpace(src.Oracle))
    {
        Console.WriteLine("Skipping a source with missing SourceSystem/Oracle."); continue;
    }
    Console.WriteLine($"== {src.SourceSystem} ==");
    long runId = await StartRun(pg, src.SourceSystem);
    int written = 0;
    try
    {
        await using var ora = new OracleConnection(src.Oracle);
        await ora.OpenAsync();

        // --- Extract (Oracle) ---
        var orgs      = await ExtractOrganizations(ora);
        var currencies = await ExtractCurrencies(ora);
        var companies = await ExtractCompanies(ora, src.OrgIds);
        var branches  = await ExtractBranches(ora, src.OrgIds);
        var customers = await ExtractCustomers(ora);
        var vendors   = await ExtractVendors(ora);
        var companyIds = companies.Select(c => c.CompanyId).ToArray();

        // --- Transform + Load (reusable DwLoader) ---
        written += Log("dim_organization", await loader.LoadOrganizations(src.SourceSystem, orgs));
        written += Log("dim_currency",     await loader.LoadCurrencies(src.SourceSystem, currencies));
        written += Log("dim_company",      await loader.LoadCompanies(src.SourceSystem, companies, expireOrgScope: src.OrgIds));
        written += Log("dim_branch",       await loader.LoadBranches(src.SourceSystem, branches, expireCompanyScope: companyIds));
        written += Log("dim_customer",     await loader.LoadCustomers(src.SourceSystem, customers));
        written += Log("dim_vendor",       await loader.LoadVendors(src.SourceSystem, vendors));

        await FinishRun(pg, runId, "SUCCESS", written, null);
        Console.WriteLine($"   {src.SourceSystem}: {written} version(s) written.");
    }
    catch (Exception ex)
    {
        await FinishRun(pg, runId, "FAILED", written, ex.Message);
        Console.WriteLine($"   {src.SourceSystem}: FAILED — {ex.Message}");
    }
}

static int Log(string dim, LoadResult r)
{
    Console.WriteLine($"   {dim}: {r.Source} source, {r.Written} written, {r.Expired} expired");
    return r.Written;
}

// ===========================================================================
// Extract (Oracle -> source rows). Only the E lives here; T+L is in DwLoader.
// ===========================================================================
static async Task<List<OrganizationRow>> ExtractOrganizations(OracleConnection ora)
{
    var list = new List<OrganizationRow>();
    using var cmd = new OracleCommand("SELECT ID, NAME FROM SM_ORGANIZATION_MASTER WHERE IS_DELETED = 0", ora);
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync()) list.Add(new OrganizationRow(Convert.ToInt32(r["ID"]), NStr(r["NAME"])));
    return list;
}

static async Task<List<CurrencyRow>> ExtractCurrencies(OracleConnection ora)
{
    var list = new List<CurrencyRow>();
    using var cmd = new OracleCommand("SELECT ID, CODE, NAME FROM OM_CURRENCY_SETUP", ora);
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync()) list.Add(new CurrencyRow(Convert.ToInt32(r["ID"]), NStr(r["CODE"]), NStr(r["NAME"])));
    return list;
}

static async Task<List<CompanyRow>> ExtractCompanies(OracleConnection ora, int[]? orgIds)
{
    var (inClause, ids) = OrgIn(orgIds);
    string sql = "SELECT ID, NAME, ORGANIZATION_ID, CURRENCY_ID FROM SM_COMPANY_MASTER WHERE IS_DELETED = 0"
        + (inClause.Length > 0 ? " AND ORGANIZATION_ID" + inClause : "");
    var list = new List<CompanyRow>();
    using var cmd = new OracleCommand(sql, ora) { BindByName = true };
    for (int i = 0; i < ids.Length; i++) cmd.Parameters.Add(new OracleParameter("o" + i, ids[i]));
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
        list.Add(new CompanyRow(Convert.ToInt32(r["ID"]), NStr(r["NAME"]), NInt(r["ORGANIZATION_ID"]), NInt(r["CURRENCY_ID"])));
    return list;
}

static async Task<List<BranchRow>> ExtractBranches(OracleConnection ora, int[]? orgIds)
{
    var (inClause, ids) = OrgIn(orgIds);
    string sql = "SELECT d.ID, d.NAME, d.COMPANY_ID FROM FM_DIVISION d JOIN SM_COMPANY_MASTER c ON c.ID = d.COMPANY_ID "
        + "WHERE NVL(d.IS_DELETED,0) = 0 AND NVL(c.IS_DELETED,0) = 0"
        + (inClause.Length > 0 ? " AND c.ORGANIZATION_ID" + inClause : "");
    var list = new List<BranchRow>();
    using var cmd = new OracleCommand(sql, ora) { BindByName = true };
    for (int i = 0; i < ids.Length; i++) cmd.Parameters.Add(new OracleParameter("o" + i, ids[i]));
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
        list.Add(new BranchRow(Convert.ToInt32(r["ID"]), NStr(r["NAME"]), NInt(r["COMPANY_ID"])));
    return list;
}

static async Task<List<CustomerRow>> ExtractCustomers(OracleConnection ora)
{
    var list = new List<CustomerRow>();
    using var cmd = new OracleCommand("SELECT ID, NAME, DISPLAY_NAME FROM FM_CUSTOMER_MASTER WHERE NVL(IS_DELETED,0) = 0", ora);
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
        list.Add(new CustomerRow(Convert.ToInt32(r["ID"]), NStr(r["NAME"]), NStr(r["DISPLAY_NAME"])));
    return list;
}

static async Task<List<VendorRow>> ExtractVendors(OracleConnection ora)
{
    var list = new List<VendorRow>();
    using var cmd = new OracleCommand("SELECT ID, NAME, DISPLAY_NAME FROM FM_SUPPLIER_MASTER WHERE NVL(IS_DELETED,0) = 0", ora);
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
        list.Add(new VendorRow(Convert.ToInt32(r["ID"]), NStr(r["NAME"]), NStr(r["DISPLAY_NAME"])));
    return list;
}

static int? NInt(object v) => v is DBNull or null ? null : Convert.ToInt32(v);
static string? NStr(object v) => v is DBNull or null ? null : v.ToString();
static (string clause, int[] ids) OrgIn(int[]? orgIds)
    => (orgIds is { Length: > 0 } ? " IN (" + string.Join(", ", orgIds.Select((_, i) => ":o" + i)) + ")" : "", orgIds ?? []);

// ===========================================================================
// etl_run_log (orchestration)
// ===========================================================================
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
    public int[]? OrgIds { get; init; }   // restrict companies + branches to these orgs; null/empty = all
}
