// ============================================================================
// Alkanzi ERP Data Warehouse — ETL (SCD Type 2 dimension load).
//
// For each configured source database it opens Oracle and loads the tenant +
// reference dimensions into the Postgres `dw` star schema as SCD Type 2:
//   * new business key            -> insert a current version
//   * changed tracked attributes  -> expire the current version + insert a new one
//   * business key gone from source-> expire the current version (kept for history)
// Every row is stamped with the source's `source_system` code so ids from
// different DBs never collide. Each source's run is logged to dw.etl_run_log.
//
// Load order: organizations -> currencies -> companies (resolve current org +
// currency version keys) -> branches (resolve current company version key).
//
// Config (appsettings.json + user secrets + ALKANZI_ env vars):
//   Warehouse:Postgres   — Npgsql connection to alkanzi_erp (password via secrets).
//   Sources[]            — { SourceSystem, Oracle, OrgIds? } per source DB.
//     OrgIds (optional)  — restrict companies/branches to these organization ids
//                          (e.g. [21] = Fakhruddin Properties Group). Orgs +
//                          currencies always load in full (reference data).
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
        Console.WriteLine("Skipping a source with missing SourceSystem/Oracle."); continue;
    }
    Console.WriteLine($"== {src.SourceSystem} ==");
    long runId = await StartRun(pg, src.SourceSystem);
    int versions = 0;
    try
    {
        await using var ora = new OracleConnection(src.Oracle);
        await ora.OpenAsync();
        versions += await LoadOrganizations(pg, ora, src.SourceSystem);
        versions += await LoadCurrencies(pg, ora, src.SourceSystem);
        var (coVersions, companyIds) = await LoadCompanies(pg, ora, src.SourceSystem, src.OrgIds);
        versions += coVersions;
        versions += await LoadBranches(pg, ora, src.SourceSystem, src.OrgIds, companyIds);
        await FinishRun(pg, runId, "SUCCESS", versions, null);
        Console.WriteLine($"   {src.SourceSystem}: {versions} version(s) written.");
    }
    catch (Exception ex)
    {
        await FinishRun(pg, runId, "FAILED", versions, ex.Message);
        Console.WriteLine($"   {src.SourceSystem}: FAILED — {ex.Message}");
    }
}

// ===========================================================================
// SCD2 core
// ===========================================================================

// Insert/expire a single business key's row as SCD Type 2. Returns 1 if a new
// version was written (new key or a tracked attribute changed), else 0.
static async Task<int> Scd2Upsert(NpgsqlDataSource pg, string table, string idCol,
                                  string ss, int idVal, (string col, object? val)[] attrs)
{
    string cols = string.Join(", ", attrs.Select(a => a.col));
    object?[]? cur = null;
    await using (var sel = pg.CreateCommand($"SELECT {cols} FROM dw.{table} WHERE source_system=@ss AND {idCol}=@id AND is_current"))
    {
        sel.Parameters.AddWithValue("ss", ss);
        sel.Parameters.AddWithValue("id", idVal);
        await using var rr = await sel.ExecuteReaderAsync();
        if (await rr.ReadAsync())
        {
            cur = new object?[attrs.Length];
            for (int i = 0; i < attrs.Length; i++) cur[i] = rr.IsDBNull(i) ? null : rr.GetValue(i);
        }
    }
    // Unchanged? (string compare is safe for our int/text attributes.)
    if (cur != null)
    {
        bool same = true;
        for (int i = 0; i < attrs.Length; i++)
        {
            object? a = cur[i], b = attrs[i].val;
            if (a is null && b is null) continue;
            if (a is null || b is null || a.ToString() != b.ToString()) { same = false; break; }
        }
        if (same) return 0;
    }
    // Expire the current version (if any) then insert the new one, in ONE transaction
    // so the INSERT sees the old row already expired (satisfies the "one current per
    // business key" partial unique index — a single-statement CTE would not).
    await using var conn = await pg.OpenConnectionAsync();
    await using var tx = await conn.BeginTransactionAsync();
    if (cur != null)
    {
        await using var exp = new NpgsqlCommand(
            $"UPDATE dw.{table} SET is_current=false, valid_to=now() WHERE source_system=@ss AND {idCol}=@id AND is_current", conn, tx);
        exp.Parameters.AddWithValue("ss", ss);
        exp.Parameters.AddWithValue("id", idVal);
        await exp.ExecuteNonQueryAsync();
    }
    string insCols = "source_system, " + idCol + ", " + string.Join(", ", attrs.Select(a => a.col));
    string insVals = "@ss, @id, " + string.Join(", ", attrs.Select((_, i) => "@a" + i));
    await using (var ins = new NpgsqlCommand(
        $"INSERT INTO dw.{table} ({insCols}, is_current, valid_from) VALUES ({insVals}, true, now())", conn, tx))
    {
        ins.Parameters.AddWithValue("ss", ss);
        ins.Parameters.AddWithValue("id", idVal);
        for (int i = 0; i < attrs.Length; i++) ins.Parameters.AddWithValue("a" + i, attrs[i].val ?? DBNull.Value);
        await ins.ExecuteNonQueryAsync();
    }
    await tx.CommitAsync();
    return 1;
}

// Expire current rows for this source whose business id wasn't seen this run
// (source deletes). Optional extra scope, e.g. an org or company filter. Skips
// when nothing was seen, so a transient empty extract can't expire everything.
static async Task<int> ExpireMissing(NpgsqlDataSource pg, string table, string idCol, string ss,
                                     int[] seen, string scopeSql = "", string? scopeParam = null, int[]? scopeVals = null)
{
    if (seen.Length == 0) return 0;
    await using var cmd = pg.CreateCommand(
        $"UPDATE dw.{table} SET is_current=false, valid_to=now() " +
        $"WHERE source_system=@ss AND is_current AND NOT ({idCol} = ANY(@seen))" + scopeSql);
    cmd.Parameters.AddWithValue("ss", ss);
    cmd.Parameters.AddWithValue("seen", seen);
    if (scopeParam != null && scopeVals != null) cmd.Parameters.AddWithValue(scopeParam, scopeVals);
    return await cmd.ExecuteNonQueryAsync();
}

// Surrogate key of the CURRENT version of a parent dim (for FK resolution).
static async Task<object> CurrentKey(NpgsqlDataSource pg, string table, string keyCol, string idCol, string ss, int? idVal)
{
    if (idVal is null) return DBNull.Value;
    await using var cmd = pg.CreateCommand($"SELECT {keyCol} FROM dw.{table} WHERE source_system=@ss AND {idCol}=@id AND is_current");
    cmd.Parameters.AddWithValue("ss", ss);
    cmd.Parameters.AddWithValue("id", idVal.Value);
    return await cmd.ExecuteScalarAsync() ?? DBNull.Value;
}

static int? NInt(object v) => v is DBNull or null ? null : Convert.ToInt32(v);
static string? NStr(object v) => v is DBNull or null ? null : v.ToString();

static (string clause, int[] ids) OrgIn(int[]? orgIds)
    => (orgIds is { Length: > 0 } ? " IN (" + string.Join(", ", orgIds.Select((_, i) => ":o" + i)) + ")" : "", orgIds ?? []);

// ===========================================================================
// Dimension loaders
// ===========================================================================

static async Task<int> LoadOrganizations(NpgsqlDataSource pg, OracleConnection ora, string ss)
{
    int v = 0; var seen = new List<int>();
    using var cmd = new OracleCommand("SELECT ID, NAME FROM SM_ORGANIZATION_MASTER WHERE IS_DELETED = 0", ora);
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        int id = Convert.ToInt32(r["ID"]); seen.Add(id);
        v += await Scd2Upsert(pg, "dim_organization", "org_id", ss, id, [("name", NStr(r["NAME"]))]);
    }
    int exp = await ExpireMissing(pg, "dim_organization", "org_id", ss, [.. seen]);
    Console.WriteLine($"   dim_organization: {seen.Count} source, {v} written, {exp} expired");
    return v;
}

static async Task<int> LoadCurrencies(NpgsqlDataSource pg, OracleConnection ora, string ss)
{
    int v = 0; var seen = new List<int>();
    using var cmd = new OracleCommand("SELECT ID, CODE, NAME FROM OM_CURRENCY_SETUP", ora);
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        int id = Convert.ToInt32(r["ID"]); seen.Add(id);
        v += await Scd2Upsert(pg, "dim_currency", "currency_id", ss, id,
            [("code", NStr(r["CODE"])), ("name", NStr(r["NAME"]))]);
    }
    int exp = await ExpireMissing(pg, "dim_currency", "currency_id", ss, [.. seen]);
    Console.WriteLine($"   dim_currency: {seen.Count} source, {v} written, {exp} expired");
    return v;
}

static async Task<(int versions, int[] companyIds)> LoadCompanies(NpgsqlDataSource pg, OracleConnection ora, string ss, int[]? orgIds)
{
    var (inClause, ids) = OrgIn(orgIds);
    string extract = "SELECT ID, NAME, ORGANIZATION_ID, CURRENCY_ID FROM SM_COMPANY_MASTER WHERE IS_DELETED = 0"
        + (inClause.Length > 0 ? " AND ORGANIZATION_ID" + inClause : "");
    int v = 0; var seen = new List<int>();
    using var cmd = new OracleCommand(extract, ora) { BindByName = true };
    for (int i = 0; i < ids.Length; i++) cmd.Parameters.Add(new OracleParameter("o" + i, ids[i]));
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        int id = Convert.ToInt32(r["ID"]); seen.Add(id);
        int? orgId = NInt(r["ORGANIZATION_ID"]);
        int? curId = NInt(r["CURRENCY_ID"]);
        object orgKey = await CurrentKey(pg, "dim_organization", "organization_key", "org_id", ss, orgId);
        object curKey = await CurrentKey(pg, "dim_currency", "currency_key", "currency_id", ss, curId);
        v += await Scd2Upsert(pg, "dim_company", "company_id", ss, id,
            [("name", NStr(r["NAME"])), ("organization_id", orgId), ("organization_key", orgKey is DBNull ? null : orgKey),
             ("currency_id", curId), ("currency_key", curKey is DBNull ? null : curKey)]);
    }
    // Expire companies gone from the source, scoped to the loaded orgs.
    string scope = ids.Length > 0 ? " AND organization_id = ANY(@orgids)" : "";
    int exp = await ExpireMissing(pg, "dim_company", "company_id", ss, [.. seen], scope, ids.Length > 0 ? "orgids" : null, ids.Length > 0 ? ids : null);
    Console.WriteLine($"   dim_company: {seen.Count} source, {v} written, {exp} expired");
    return (v, [.. seen]);
}

static async Task<int> LoadBranches(NpgsqlDataSource pg, OracleConnection ora, string ss, int[]? orgIds, int[] companyIds)
{
    var (inClause, ids) = OrgIn(orgIds);
    string extract = "SELECT d.ID, d.NAME, d.COMPANY_ID "
        + "FROM FM_DIVISION d JOIN SM_COMPANY_MASTER c ON c.ID = d.COMPANY_ID "
        + "WHERE NVL(d.IS_DELETED,0) = 0 AND NVL(c.IS_DELETED,0) = 0"
        + (inClause.Length > 0 ? " AND c.ORGANIZATION_ID" + inClause : "");
    int v = 0; var seen = new List<int>();
    using var cmd = new OracleCommand(extract, ora) { BindByName = true };
    for (int i = 0; i < ids.Length; i++) cmd.Parameters.Add(new OracleParameter("o" + i, ids[i]));
    using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        int id = Convert.ToInt32(r["ID"]); seen.Add(id);
        int? compId = NInt(r["COMPANY_ID"]);
        object compKey = await CurrentKey(pg, "dim_company", "company_key", "company_id", ss, compId);
        v += await Scd2Upsert(pg, "dim_branch", "branch_id", ss, id,
            [("name", NStr(r["NAME"])), ("company_id", compId), ("company_key", compKey is DBNull ? null : compKey)]);
    }
    // Expire branches gone from the source, among the companies we loaded.
    string scope = companyIds.Length > 0 ? " AND company_id = ANY(@cids)" : "";
    int exp = await ExpireMissing(pg, "dim_branch", "branch_id", ss, [.. seen], scope,
        companyIds.Length > 0 ? "cids" : null, companyIds.Length > 0 ? companyIds : null);
    Console.WriteLine($"   dim_branch: {seen.Count} source, {v} written, {exp} expired");
    return v;
}

// ===========================================================================
// etl_run_log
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
