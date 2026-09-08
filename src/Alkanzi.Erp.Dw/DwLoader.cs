using Npgsql;

namespace Alkanzi.Erp.Dw;

/// <summary>
/// Loads master dimensions into the Postgres `dw` star schema as SCD Type 2.
/// Source-agnostic: callers pass (source_system, rows); this owns the Transform
/// (stamp source_system, resolve current dim keys) and Load (upsert + expire).
///
/// Load order still matters for FK resolution — load organizations + currencies
/// before companies, and companies before branches.
/// </summary>
public sealed class DwLoader(NpgsqlDataSource pg)
{
    // ---- Public loaders -----------------------------------------------------

    public async Task<LoadResult> LoadOrganizations(string ss, IReadOnlyList<OrganizationRow> rows, LoadOptions? opts = null)
    {
        int written = 0; var seen = new List<int>();
        foreach (var r in rows)
        {
            seen.Add(r.OrgId);
            written += await Scd2Upsert("dim_organization", "org_id", ss, r.OrgId, [("name", r.Name)]);
        }
        int expired = await ExpireMissingIf(opts, "dim_organization", "org_id", ss, seen);
        return new LoadResult(rows.Count, written, expired);
    }

    public async Task<LoadResult> LoadCurrencies(string ss, IReadOnlyList<CurrencyRow> rows, LoadOptions? opts = null)
    {
        int written = 0; var seen = new List<int>();
        foreach (var r in rows)
        {
            seen.Add(r.CurrencyId);
            written += await Scd2Upsert("dim_currency", "currency_id", ss, r.CurrencyId, [("code", r.Code), ("name", r.Name)]);
        }
        int expired = await ExpireMissingIf(opts, "dim_currency", "currency_id", ss, seen);
        return new LoadResult(rows.Count, written, expired);
    }

    // expireOrgScope: restrict the delete sweep to these org ids (matches a scoped
    // load, e.g. only org 21). Null = the whole source_system.
    public async Task<LoadResult> LoadCompanies(string ss, IReadOnlyList<CompanyRow> rows, int[]? expireOrgScope = null, LoadOptions? opts = null)
    {
        int written = 0; var seen = new List<int>();
        foreach (var r in rows)
        {
            seen.Add(r.CompanyId);
            int? orgKey = await CurrentKey("dim_organization", "organization_key", "org_id", ss, r.OrganizationId);
            int? curKey = await CurrentKey("dim_currency", "currency_key", "currency_id", ss, r.CurrencyId);
            written += await Scd2Upsert("dim_company", "company_id", ss, r.CompanyId,
                [("name", r.Name), ("organization_id", r.OrganizationId), ("organization_key", orgKey),
                 ("currency_id", r.CurrencyId), ("currency_key", curKey)]);
        }
        int expired = await ExpireMissingIf(opts, "dim_company", "company_id", ss, seen,
            expireOrgScope is { Length: > 0 } ? "organization_id" : null, expireOrgScope);
        return new LoadResult(rows.Count, written, expired);
    }

    // expireCompanyScope: usually the company ids just loaded, so only their
    // branches are swept. Null = the whole source_system.
    public async Task<LoadResult> LoadBranches(string ss, IReadOnlyList<BranchRow> rows, int[]? expireCompanyScope = null, LoadOptions? opts = null)
    {
        int written = 0; var seen = new List<int>();
        foreach (var r in rows)
        {
            seen.Add(r.BranchId);
            int? compKey = await CurrentKey("dim_company", "company_key", "company_id", ss, r.CompanyId);
            written += await Scd2Upsert("dim_branch", "branch_id", ss, r.BranchId,
                [("name", r.Name), ("company_id", r.CompanyId), ("company_key", compKey)]);
        }
        int expired = await ExpireMissingIf(opts, "dim_branch", "branch_id", ss, seen,
            expireCompanyScope is { Length: > 0 } ? "company_id" : null, expireCompanyScope);
        return new LoadResult(rows.Count, written, expired);
    }

    public async Task<LoadResult> LoadCustomers(string ss, IReadOnlyList<CustomerRow> rows, LoadOptions? opts = null)
    {
        int written = 0; var seen = new List<int>();
        foreach (var r in rows)
        {
            seen.Add(r.CustomerId);
            written += await Scd2Upsert("dim_customer", "customer_id", ss, r.CustomerId,
                [("name", r.Name), ("display_name", r.DisplayName)]);
        }
        int expired = await ExpireMissingIf(opts, "dim_customer", "customer_id", ss, seen);
        return new LoadResult(rows.Count, written, expired);
    }

    public async Task<LoadResult> LoadVendors(string ss, IReadOnlyList<VendorRow> rows, LoadOptions? opts = null)
    {
        int written = 0; var seen = new List<int>();
        foreach (var r in rows)
        {
            seen.Add(r.VendorId);
            written += await Scd2Upsert("dim_vendor", "vendor_id", ss, r.VendorId,
                [("name", r.Name), ("display_name", r.DisplayName)]);
        }
        int expired = await ExpireMissingIf(opts, "dim_vendor", "vendor_id", ss, seen);
        return new LoadResult(rows.Count, written, expired);
    }

    // ---- SCD2 core ----------------------------------------------------------

    // Insert/expire one business key as SCD Type 2. Returns 1 if a new version was
    // written (new key or a tracked attribute changed), else 0.
    private async Task<int> Scd2Upsert(string table, string idCol, string ss, int idVal, (string col, object? val)[] attrs)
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
        // Expire current then insert new — one transaction so the INSERT sees the
        // old row already expired (satisfies the "one current" partial unique index).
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

    private async Task<int> ExpireMissingIf(LoadOptions? opts, string table, string idCol, string ss,
                                            List<int> seen, string? scopeCol = null, int[]? scopeVals = null)
    {
        if (opts is { ExpireMissing: false }) return 0;
        if (seen.Count == 0) return 0;   // never mass-expire on an empty set
        string scope = scopeCol != null ? $" AND {scopeCol} = ANY(@scope)" : "";
        await using var cmd = pg.CreateCommand(
            $"UPDATE dw.{table} SET is_current=false, valid_to=now() " +
            $"WHERE source_system=@ss AND is_current AND NOT ({idCol} = ANY(@seen))" + scope);
        cmd.Parameters.AddWithValue("ss", ss);
        cmd.Parameters.AddWithValue("seen", seen.ToArray());
        if (scopeCol != null) cmd.Parameters.AddWithValue("scope", scopeVals!);
        return await cmd.ExecuteNonQueryAsync();
    }

    // Surrogate key of the CURRENT version of a parent dim (FK resolution).
    private async Task<int?> CurrentKey(string table, string keyCol, string idCol, string ss, int? idVal)
    {
        if (idVal is null) return null;
        await using var cmd = pg.CreateCommand($"SELECT {keyCol} FROM dw.{table} WHERE source_system=@ss AND {idCol}=@id AND is_current");
        cmd.Parameters.AddWithValue("ss", ss);
        cmd.Parameters.AddWithValue("id", idVal.Value);
        var r = await cmd.ExecuteScalarAsync();
        return r is null or DBNull ? null : Convert.ToInt32(r);
    }
}
