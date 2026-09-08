namespace Alkanzi.Erp.Dw;

// Raw source rows handed to DwLoader. The caller (an ETL, an API, a test) fills
// these however it extracted them; the loader owns Transform + Load. Ids are the
// SOURCE business ids — the loader pairs them with source_system.

public sealed record OrganizationRow(int OrgId, string? Name);

public sealed record CurrencyRow(int CurrencyId, string? Code, string? Name);

public sealed record CompanyRow(int CompanyId, string? Name, int? OrganizationId, int? CurrencyId);

public sealed record BranchRow(int BranchId, string? Name, int? CompanyId);

public sealed record CustomerRow(int CustomerId, string? Name, string? DisplayName);

public sealed record VendorRow(int VendorId, string? Name, string? DisplayName);

/// <summary>Outcome of one Load call.</summary>
/// <param name="Source">Rows received.</param>
/// <param name="Written">New SCD2 versions written (new key or a tracked change).</param>
/// <param name="Expired">Current versions expired (business key gone from the set).</param>
public sealed record LoadResult(int Source, int Written, int Expired);

public sealed class LoadOptions
{
    /// <summary>
    /// When true (default) the loader expires current rows whose business key is not
    /// in the passed set — so the call MUST carry the COMPLETE current set for the
    /// source (and scope). Set false for partial/streaming loads.
    /// </summary>
    public bool ExpireMissing { get; init; } = true;
}
