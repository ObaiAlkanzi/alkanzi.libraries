using System.Data;
using System.Diagnostics;
using System.Globalization;
using Alkanzi.ErpServices.EInvoice;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Oracle.ManagedDataAccess.Client;
using Xunit.Abstractions;

namespace Alkanzi.ErpServices.OracleTests;

/// <summary>
/// Proves <see cref="ErpEInvoiceStagingService"/> against the real ERP: stages one
/// document of each source by ID inside a transaction that is rolled back (nothing is
/// committed), checks the staged header / lines, and — the slow test — compares the
/// staged values with what the old views (EI_FLX_ORDERS_V / EI_FLX_ORDERS_DTL_V) give
/// for the same document.
/// </summary>
/// <remarks>
/// Needs the FLX e-invoice objects (Flexion Database/EINV_FLX_MAPPING.sql). On a database
/// without them the tests report that in the output and return without asserting.
/// </remarks>
[Collection(ErpOracleCollection.Name)]
public class ErpEInvoiceStagingOracleTests(ErpServicesFixture fixture, ITestOutputHelper output)
{
    private readonly ErpServicesFixture _fixture = fixture;
    private readonly ITestOutputHelper _output = output;

    // ================================================================================================
    //  YOUR TEST DOCUMENTS - put the invoices you want to check here (table, header ID, DOC_TYPE or null).
    //  Used by  My_documents_stage_and_show_every_value  (fast: prints every staged header + line value)
    //  and      My_documents_equal_the_old_views         (slow: ~3 min per document).
    //  DOC_TYPE (optional) must match the row - leave null to skip that check.
    // ================================================================================================
    public static TheoryData<string, long, string?> MyDocuments => new()
    {
        { "FM_SERVICE_HDR", 66478, null },//66478
        // { "FM_SERVICE_HDR", 12345, "LeaseSales" },   // e.g. one with several lines
        // { "FM_POS_HDR",     2309,  null },
        // { "FM_REVENUE",     33508, null },           // revenue / a credit note (381)
    };

    // newest document of the source that has lines (revenue: any row - it is one line itself)
    private static string PickSql(EInvoiceSource s) => s switch
    {
        EInvoiceSource.Service => """
            SELECT ID FROM (SELECT H.ID FROM FM_SERVICE_HDR H
                             WHERE NVL(H.IS_DELETED, 0) = 0 AND UPPER(H.DOC_TYPE) NOT LIKE '%PURCHASE%'
                               AND EXISTS (SELECT 1 FROM FM_SERVICE_DTL D WHERE D.HDR_ID = H.ID AND NVL(D.IS_DELETED, 0) = 0)
                             ORDER BY H.ID DESC) WHERE ROWNUM = 1
            """,
        EInvoiceSource.Pos => """
            SELECT ID FROM (SELECT H.ID FROM FM_POS_HDR H
                             WHERE NVL(H.IS_DELETED, 0) = 0
                               AND EXISTS (SELECT 1 FROM FM_POS_DTL D WHERE D.HDR_ID = H.ID AND NVL(D.IS_DELETED, 0) = 0)
                             ORDER BY H.ID DESC) WHERE ROWNUM = 1
            """,
        _ => """
            SELECT ID FROM (SELECT H.ID FROM FM_REVENUE H WHERE NVL(H.IS_DELETED, 0) = 0 ORDER BY H.ID DESC) WHERE ROWNUM = 1
            """,
    };

    private static string TableOf(EInvoiceSource s) => s switch
    {
        EInvoiceSource.Service => "FM_SERVICE_HDR",
        EInvoiceSource.Pos => "FM_POS_HDR",
        _ => "FM_REVENUE",
    };

    private static async Task<bool> HasFlxObjectsAsync(DbContext context)
    {
        var conn = (OracleConnection)context.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync();
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM ALL_OBJECTS
             WHERE OBJECT_NAME IN ('EI_FLX_ORDERS', 'EI_FLX_ORDERS_DTL', 'EI_FLX_BUYER_V', 'EI_FLX_SELLER',
                                   'EI_FLX_TAX_SCOPE_MAP', 'EI_FLX_DOC_TYPE_MAP', 'EI_FLX_AUTHORITY_MAP')
               AND OWNER = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA')
            """;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 7;
    }

    private static async Task<long?> ScalarAsync(DbContext context, string sql, long? bind = null)
    {
        var conn = (OracleConnection)context.Database.GetDbConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = (OracleTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();
        if (bind.HasValue)
        {
            cmd.BindByName = true;
            cmd.Parameters.Add("ns", OracleDbType.Int64).Value = bind.Value;
        }

        var v = await cmd.ExecuteScalarAsync();
        return v is null or DBNull ? null : Convert.ToInt64(v, CultureInfo.InvariantCulture);
    }

    private static async Task<List<Dictionary<string, string?>>> RowsAsync(DbContext context, string sql, long nSerial)
    {
        var conn = (OracleConnection)context.Database.GetDbConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 1800;
        cmd.Transaction = (OracleTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();
        cmd.BindByName = true;
        cmd.Parameters.Add("ns", OracleDbType.Int64).Value = nSerial;
        await using var rd = await cmd.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, string?>>();
        while (await rd.ReadAsync())
        {
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rd.FieldCount; i++)
            {
                row[rd.GetName(i)] = rd.IsDBNull(i) ? null : Convert.ToString(rd.GetValue(i), CultureInfo.InvariantCulture)?.Trim();
            }

            rows.Add(row);
        }

        return rows;
    }

    [Fact]
    public void NSerial_round_trips()
    {
        Assert.Equal(10000066477L, EInvoiceStagingOptions.NSerialOf(EInvoiceSource.Service, 66477));
        Assert.Equal((EInvoiceSource.Revenue, 5512L), EInvoiceStagingOptions.Split(30000005512L));
        Assert.Null(EInvoiceStagingOptions.Split(40000000001L));
        Assert.Equal(EInvoiceSource.Pos, EInvoiceStagingOptions.SourceOf(" fm_pos_hdr "));
        Assert.Null(EInvoiceStagingOptions.SourceOf("FM_JOURNAL_HDR"));
    }

    [DockerTheory]
    [InlineData(EInvoiceSource.Service)]
    [InlineData(EInvoiceSource.Pos)]
    [InlineData(EInvoiceSource.Revenue)]
    public async Task StagesById(EInvoiceSource source)
    {
        await using var context = _fixture.CreateContext();
        if (!await HasFlxObjectsAsync(context))
        {
            _output.WriteLine("EI_FLX_* objects are not on this database - nothing to verify.");
            return;
        }

        var id = await ScalarAsync(context, PickSql(source));
        if (id is null)
        {
            _output.WriteLine($"No {TableOf(source)} document with lines on this database.");
            return;
        }

        await using var tx = await context.Database.BeginTransactionAsync();   // rolled back below
        var service = new ErpEInvoiceStagingService(context);
        var sw = Stopwatch.StartNew();
        var result = await service.StageAsync(new EInvoiceStageRequest(TableOf(source), id.Value, Reload: true));
        sw.Stop();
        _output.WriteLine($"{TableOf(source)} ID {id}: {result.Message} in {sw.ElapsedMilliseconds} ms");
        if (result.UnfilledColumns.Count > 0)
        {
            _output.WriteLine("Not filled: " + string.Join(", ", result.UnfilledColumns));
        }

        var nSerial = EInvoiceStagingOptions.NSerialOf(source, id.Value);
        Assert.Equal(nSerial, result.NSerial);
        Assert.False(result.AlreadyStaged);
        Assert.Equal(1, result.HeaderRows);
        Assert.True(result.LineRows > 0);
        Assert.Equal(1, await ScalarAsync(context, "SELECT COUNT(*) FROM EI_FLX_ORDERS WHERE NSERIAL = :ns", nSerial));
        Assert.Equal(result.LineRows, await ScalarAsync(context, "SELECT COUNT(*) FROM EI_FLX_ORDERS_DTL WHERE NSERIAL = :ns", nSerial));

        // header total = sum of its staged lines (IBT-106, SMARTeIS EVAL_001)
        var hdr = (await RowsAsync(context, "SELECT TOTALNETAMOUNT, LINECOUNT FROM EI_FLX_ORDERS WHERE NSERIAL = :ns", nSerial)).Single();
        var sum = (await RowsAsync(context, "SELECT SUM(NAMOUNT) S, COUNT(*) C FROM EI_FLX_ORDERS_DTL WHERE NSERIAL = :ns", nSerial)).Single();
        Assert.Equal(decimal.Parse(sum["S"] ?? "0", CultureInfo.InvariantCulture), decimal.Parse(hdr["TOTALNETAMOUNT"] ?? "0", CultureInfo.InvariantCulture));
        Assert.Equal(sum["C"], hdr["LINECOUNT"]);

        // staging it again without reload is a no-op
        var again = await service.StageAsync(new EInvoiceStageRequest(TableOf(source), id.Value));
        Assert.True(again.AlreadyStaged);

        await tx.RollbackAsync();
    }

    [DockerFact]
    public async Task Refuses_unknown_tables_missing_documents_and_a_wrong_doc_type()
    {
        await using var context = _fixture.CreateContext();
        if (!await HasFlxObjectsAsync(context))
        {
            _output.WriteLine("EI_FLX_* objects are not on this database - nothing to verify.");
            return;
        }

        await using var tx = await context.Database.BeginTransactionAsync();
        var service = new ErpEInvoiceStagingService(context);

        await Assert.ThrowsAsync<EInvoiceStagingException>(() => service.StageAsync(new EInvoiceStageRequest("FM_JOURNAL_HDR", 1)));
        await Assert.ThrowsAsync<EInvoiceStagingException>(() => service.StageAsync(new EInvoiceStageRequest("FM_SERVICE_HDR", 9_999_999_999)));

        var id = await ScalarAsync(context, PickSql(EInvoiceSource.Service));
        if (id is not null)
        {
            var ex = await Assert.ThrowsAsync<EInvoiceStagingException>(
                () => service.StageAsync(new EInvoiceStageRequest("FM_SERVICE_HDR", id.Value, DocType: "NOT-A-DOC-TYPE", Reload: true)));
            _output.WriteLine(ex.Message);
        }

        await tx.RollbackAsync();
    }

    /// <summary>
    /// The staged values must equal what the old views give for the same document.
    /// SLOW: the views total every invoice (that is why the service exists) — minutes per source.
    /// Run on its own: <c>dotnet test --filter Category=EInvoiceViewParity</c>.
    /// </summary>
    [DockerTheory]
    [Trait("Category", "EInvoiceViewParity")]
    [InlineData(EInvoiceSource.Service)]
    [InlineData(EInvoiceSource.Pos)]
    [InlineData(EInvoiceSource.Revenue)]
    public async Task Staged_values_equal_the_old_views(EInvoiceSource source)
    {
        await using var context = _fixture.CreateContext();
        if (!await HasFlxObjectsAsync(context))
        {
            _output.WriteLine("EI_FLX_* objects are not on this database - nothing to verify.");
            return;
        }

        var id = await ScalarAsync(context, PickSql(source));
        if (id is null)
        {
            _output.WriteLine($"No {TableOf(source)} document with lines on this database.");
            return;
        }

        var nSerial = EInvoiceStagingOptions.NSerialOf(source, id.Value);
        await using var tx = await context.Database.BeginTransactionAsync();
        await new ErpEInvoiceStagingService(context).StageAsync(new EInvoiceStageRequest(TableOf(source), id.Value, Reload: true));

        var sw = Stopwatch.StartNew();
        var viewHdr = await RowsAsync(context, "SELECT * FROM EI_FLX_ORDERS_V WHERE NSERIAL = :ns", nSerial);
        var viewLines = await RowsAsync(context, "SELECT * FROM EI_FLX_ORDERS_DTL_V WHERE NSERIAL = :ns ORDER BY LINENO", nSerial);
        _output.WriteLine($"{TableOf(source)} ID {id}: the views took {sw.Elapsed.TotalSeconds:N0} s");
        var stgHdr = await RowsAsync(context, "SELECT * FROM EI_FLX_ORDERS WHERE NSERIAL = :ns", nSerial);
        var stgLines = await RowsAsync(context, "SELECT * FROM EI_FLX_ORDERS_DTL WHERE NSERIAL = :ns ORDER BY LINENO", nSerial);
        await tx.RollbackAsync();

        var diffs = new List<string>();
        void Compare(string what, Dictionary<string, string?> view, Dictionary<string, string?> staged)
        {
            foreach (var (col, v) in view)
            {
                if (staged.TryGetValue(col, out var s) && !string.Equals(v, s, StringComparison.Ordinal))
                {
                    diffs.Add($"{what}.{col}: view '{v}' / staged '{s}'");
                }
            }
        }

        Assert.Single(viewHdr);
        Assert.Single(stgHdr);
        Compare("H", viewHdr[0], stgHdr[0]);
        Assert.Equal(viewLines.Count, stgLines.Count);
        for (var i = 0; i < viewLines.Count; i++)
        {
            Compare("L" + (i + 1), viewLines[i], stgLines[i]);
        }

        foreach (var d in diffs)
        {
            _output.WriteLine(d);
        }

        Assert.Empty(diffs);
    }

    // ------------------------------------------------------------------------------------------------
    // YOUR documents (the MyDocuments list at the top)
    // ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Stages each of YOUR documents (rolled back) and prints every staged header value and
    /// every line — open the test's output in Test Explorer to check the mapping.
    /// </summary>
    [DockerTheory]
    [MemberData(nameof(MyDocuments))]
    public async Task DirectStage(string table, long id, string? docType)
    {
        await using var context = _fixture.CreateContext();
        if (!await HasFlxObjectsAsync(context))
        {
            _output.WriteLine("EI_FLX_* objects are not on this database - nothing to verify.");
            return;
        }

        await using var tx = await context.Database.BeginTransactionAsync();   // rolled back below
        var sw = Stopwatch.StartNew();
        var result = await new ErpEInvoiceStagingService(context)
            .StageAsync(new EInvoiceStageRequest(table, id, docType, Reload: true));
        sw.Stop();

        _output.WriteLine($"{table.ToUpperInvariant()} ID {id}  ->  NSERIAL {result.NSerial}");
        _output.WriteLine($"{result.Message}  ({sw.ElapsedMilliseconds} ms)");
        if (result.UnfilledColumns.Count > 0)
        {
            _output.WriteLine("Staging columns NOT filled: " + string.Join(", ", result.UnfilledColumns));
        }

        var hdr = (await RowsAsync(context, "SELECT * FROM EI_FLX_ORDERS WHERE NSERIAL = :ns", result.NSerial)).Single();
        _output.WriteLine("");
        _output.WriteLine("===== HEADER (EI_FLX_ORDERS) =====");
        foreach (var (col, v) in hdr)
        {
            _output.WriteLine($"{col,-28} {v ?? "(null)"}");
        }

        var lines = await RowsAsync(context, "SELECT * FROM EI_FLX_ORDERS_DTL WHERE NSERIAL = :ns ORDER BY LINENO", result.NSerial);
        for (var i = 0; i < lines.Count; i++)
        {
            _output.WriteLine("");
            _output.WriteLine($"===== LINE {i + 1} of {lines.Count} (EI_FLX_ORDERS_DTL) =====");
            foreach (var (col, v) in lines[i])
            {
                _output.WriteLine($"{col,-28} {v ?? "(null)"}");
            }
        }

        await tx.RollbackAsync();

        Assert.Equal(1, result.HeaderRows);
        Assert.Equal(lines.Count, result.LineRows);
    }

    /// <summary>YOUR documents vs the old views, value by value. SLOW (~3 min per document).</summary>
    [DockerTheory]
    [Trait("Category", "EInvoiceViewParity")]
    [MemberData(nameof(MyDocuments))]
    public async Task My_documents_equal_the_old_views(string table, long id, string? docType)
    {
        await using var context = _fixture.CreateContext();
        if (!await HasFlxObjectsAsync(context))
        {
            _output.WriteLine("EI_FLX_* objects are not on this database - nothing to verify.");
            return;
        }

        await using var tx = await context.Database.BeginTransactionAsync();
        var result = await new ErpEInvoiceStagingService(context)
            .StageAsync(new EInvoiceStageRequest(table, id, docType, Reload: true));

        var viewHdr = await RowsAsync(context, "SELECT * FROM EI_FLX_ORDERS_V WHERE NSERIAL = :ns", result.NSerial);
        var viewLines = await RowsAsync(context, "SELECT * FROM EI_FLX_ORDERS_DTL_V WHERE NSERIAL = :ns ORDER BY LINENO", result.NSerial);
        var stgHdr = await RowsAsync(context, "SELECT * FROM EI_FLX_ORDERS WHERE NSERIAL = :ns", result.NSerial);
        var stgLines = await RowsAsync(context, "SELECT * FROM EI_FLX_ORDERS_DTL WHERE NSERIAL = :ns ORDER BY LINENO", result.NSerial);
        await tx.RollbackAsync();

        var diffs = new List<string>();
        void Compare(string what, Dictionary<string, string?> view, Dictionary<string, string?> staged)
        {
            foreach (var (col, v) in view)
            {
                if (staged.TryGetValue(col, out var s) && !string.Equals(v, s, StringComparison.Ordinal))
                {
                    diffs.Add($"{what}.{col}: view '{v}' / staged '{s}'");
                }
            }
        }

        Assert.Single(viewHdr);
        Compare("H", viewHdr[0], stgHdr.Single());
        Assert.Equal(viewLines.Count, stgLines.Count);
        for (var i = 0; i < viewLines.Count; i++)
        {
            Compare("L" + (i + 1), viewLines[i], stgLines[i]);
        }

        _output.WriteLine($"{table.ToUpperInvariant()} ID {id}: {stgLines.Count} line(s), {diffs.Count} difference(s)");
        foreach (var d in diffs)
        {
            _output.WriteLine(d);
        }

        Assert.Empty(diffs);
    }
}
