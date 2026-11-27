using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Oracle.ManagedDataAccess.Client;

namespace Alkanzi.ErpServices.EInvoice;

/// <inheritdoc />
/// <remarks>
/// The SQL reproduces <c>EI_FLX_SRC_HDR_V</c>, <c>EI_FLX_ORDERS_DTL_V</c> and <c>EI_FLX_ORDERS_V</c>
/// (Flexion <c>Database/EINV_FLX_MAPPING.sql</c>) expression for expression, but for ONE document:
/// every source read is by key, so staging takes about a second instead of totalling all invoices.
/// Keep the two in step when the mapping changes.
/// </remarks>
public sealed class ErpEInvoiceStagingService : IErpEInvoiceStagingService
{
    private static readonly Regex TableName = new(@"^[A-Za-z][A-Za-z0-9_$#]*(\.[A-Za-z][A-Za-z0-9_$#]*)?$");
    private static readonly Regex ColumnName = new(@"^[A-Za-z][A-Za-z0-9_$#]*$");

    private readonly DbContext _context;
    private readonly EInvoiceStagingOptions _options;

    /// <summary>Creates the service over the ERP context's connection.</summary>
    public ErpEInvoiceStagingService(DbContext context, EInvoiceStagingOptions? options = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _options = options ?? new EInvoiceStagingOptions();
        if (!TableName.IsMatch(_options.HeaderTable) || !TableName.IsMatch(_options.LineTable))
        {
            throw new ArgumentException("EInvoiceStagingOptions: HeaderTable / LineTable are not valid table names.");
        }

        if (!ColumnName.IsMatch(_options.KeyColumn))
        {
            throw new ArgumentException("EInvoiceStagingOptions: KeyColumn is not a valid column name.");
        }
    }

    // ------------------------------------------------------------------------------------------------
    // public API
    // ------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<EInvoiceStagingResult> StageAsync(EInvoiceStageRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var source = EInvoiceStagingOptions.SourceOf(request.SourceTable)
            ?? throw new EInvoiceStagingException(
                $"'{request.SourceTable}' is not an e-invoice source (FM_SERVICE_HDR, FM_POS_HDR or FM_REVENUE).");
        if (request.Id <= 0)
        {
            throw new EInvoiceStagingException("The document ID must be a positive number.");
        }

        var nSerial = EInvoiceStagingOptions.NSerialOf(source, request.Id);
        var (connection, transaction, ownsTransaction, openedHere) = await BeginAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (request.Reload)
            {
                await DeleteStagedAsync(connection, transaction, nSerial, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var h = await CountAsync(connection, transaction, _options.HeaderTable, nSerial, cancellationToken).ConfigureAwait(false);
                var l = await CountAsync(connection, transaction, _options.LineTable, nSerial, cancellationToken).ConfigureAwait(false);
                if (h > 0 && l > 0)
                {
                    if (ownsTransaction)
                    {
                        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    }

                    return new EInvoiceStagingResult(nSerial, source, request.Id, true, h, l, Array.Empty<string>(),
                        $"Already staged ({h} header, {l} line row(s)).");
                }

                if (h > 0 || l > 0)
                {
                    // a half-staged copy (e.g. an old failed run): replace it
                    await DeleteStagedAsync(connection, transaction, nSerial, cancellationToken).ConfigureAwait(false);
                }
            }

            // 1) the source header (by key) - existence, DocType check, and the values the header SQL binds
            var hdr = await ReadSourceHeaderAsync(connection, transaction, source, request.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new EInvoiceStagingException(
                    $"{request.SourceTable.ToUpperInvariant()} ID {request.Id} was not found (or it is deleted"
                    + (source == EInvoiceSource.Service ? ", or it is a purchase" : string.Empty) + ").");
            if (!string.IsNullOrWhiteSpace(request.DocType)
                && !string.Equals(request.DocType.Trim(), hdr.DocType?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new EInvoiceStagingException(
                    $"{request.SourceTable.ToUpperInvariant()} ID {request.Id} is a '{hdr.DocType}', not a '{request.DocType}'.");
            }

            // 2) lines, then 3) the header (its totals come from the lines just staged)
            var lineCols = await ColumnsOfAsync(connection, transaction, _options.LineTable, cancellationToken).ConfigureAwait(false);
            var hdrCols = await ColumnsOfAsync(connection, transaction, _options.HeaderTable, cancellationToken).ConfigureAwait(false);

            var lines = await InsertAsync(connection, transaction, _options.LineTable, lineCols, LineColumns,
                LinesSql(source), Binds(request.Id, nSerial, hdr, linesOnly: true), cancellationToken).ConfigureAwait(false);
            if (lines == 0)
            {
                throw new EInvoiceStagingException($"{request.SourceTable.ToUpperInvariant()} ID {request.Id} has no lines.");
            }

            var headers = await InsertAsync(connection, transaction, _options.HeaderTable, hdrCols, HeaderColumns,
                HeaderSql(source), Binds(request.Id, nSerial, hdr, linesOnly: false), cancellationToken).ConfigureAwait(false);
            if (headers != 1)
            {
                throw new EInvoiceStagingException($"The e-invoice header of {request.SourceTable.ToUpperInvariant()} ID {request.Id} could not be built.");
            }

            if (ownsTransaction)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            var unfilled = hdrCols.Where(c => !HeaderColumns.Contains(c, StringComparer.OrdinalIgnoreCase) && !IsLoadedAt(c))
                .Select(c => "H." + c)
                .Concat(lineCols.Where(c => !LineColumns.Contains(c, StringComparer.OrdinalIgnoreCase) && !IsLoadedAt(c)).Select(c => "L." + c))
                .ToArray();

            return new EInvoiceStagingResult(nSerial, source, request.Id, false, headers, lines, unfilled,
                $"Staged: 1 header, {lines} line row(s)" + (unfilled.Length > 0 ? $" ({unfilled.Length} staging column(s) not mapped)" : string.Empty) + ".");
        }
        catch (Exception ex)
        {
            if (ownsTransaction)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (ex is OracleException oracle)
            {
                // first line only: no SQL text, no connection details
                throw new EInvoiceStagingException("Database error while staging: " + FirstLine(oracle.Message), oracle);
            }

            throw;
        }
        finally
        {
            if (ownsTransaction)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }

            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async Task<int> UnstageAsync(long nSerial, CancellationToken cancellationToken = default)
    {
        var (connection, transaction, ownsTransaction, openedHere) = await BeginAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var n = await DeleteStagedAsync(connection, transaction, nSerial, cancellationToken).ConfigureAwait(false);
            if (ownsTransaction)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return n;
        }
        catch (Exception) when (ownsTransaction)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (ownsTransaction)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }

            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    // ------------------------------------------------------------------------------------------------
    // connection / transaction plumbing (the caller's transaction is used when one is open)
    // ------------------------------------------------------------------------------------------------

    private async Task<(DbConnection Connection, DbTransaction Transaction, bool Owns, bool OpenedHere)> BeginAsync(CancellationToken ct)
    {
        var connection = _context.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }

        var current = _context.Database.CurrentTransaction?.GetDbTransaction();
        if (current is not null)
        {
            return (connection, current, false, openedHere);
        }

        var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        return (connection, tx, true, openedHere);
    }

    private OracleCommand Command(DbConnection connection, DbTransaction transaction, string sql)
    {
        var command = (OracleCommand)connection.CreateCommand();
        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        command.Transaction = (OracleTransaction)transaction;
        command.BindByName = true;
        command.CommandTimeout = Math.Max(5, _options.CommandTimeoutSeconds);
        return command;
    }

    private async Task<int> CountAsync(DbConnection c, DbTransaction t, string table, long nSerial, CancellationToken ct)
    {
        await using var cmd = Command(c, t, $"SELECT COUNT(*) FROM {table} WHERE {_options.KeyColumn} = :ns");
        cmd.Parameters.Add("ns", OracleDbType.Int64).Value = nSerial;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
    }

    private async Task<int> DeleteStagedAsync(DbConnection c, DbTransaction t, long nSerial, CancellationToken ct)
    {
        await using (var del = Command(c, t, $"DELETE FROM {_options.LineTable} WHERE {_options.KeyColumn} = :ns"))
        {
            del.Parameters.Add("ns", OracleDbType.Int64).Value = nSerial;
            await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var delH = Command(c, t, $"DELETE FROM {_options.HeaderTable} WHERE {_options.KeyColumn} = :ns");
        delH.Parameters.Add("ns", OracleDbType.Int64).Value = nSerial;
        return await delH.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The staging table's columns as this session sees them (describe-then-insert: missing ones are skipped).</summary>
    private async Task<List<string>> ColumnsOfAsync(DbConnection c, DbTransaction t, string table, CancellationToken ct)
    {
        try
        {
            await using var cmd = Command(c, t, $"SELECT * FROM {table} WHERE 1 = 0");
            await using var rd = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var names = new List<string>(rd.FieldCount);
            for (var i = 0; i < rd.FieldCount; i++)
            {
                names.Add(rd.GetName(i));
            }

            return names;
        }
        catch (OracleException ex)
        {
            throw new EInvoiceStagingException($"Staging table '{table}' cannot be read ({FirstLine(ex.Message)}).", ex);
        }
    }

    /// <summary>INSERT INTO table (cols ∩ produced [, LOADED_AT]) SELECT ... FROM (select).</summary>
    private async Task<int> InsertAsync(DbConnection c, DbTransaction t, string table, List<string> tableCols,
        IReadOnlyList<string> produced, string selectSql, IReadOnlyDictionary<string, object?> binds, CancellationToken ct)
    {
        var have = new HashSet<string>(tableCols, StringComparer.OrdinalIgnoreCase);
        var cols = produced.Where(have.Contains).ToList();
        if (!cols.Any(k => string.Equals(k, _options.KeyColumn, StringComparison.OrdinalIgnoreCase)))
        {
            throw new EInvoiceStagingException($"Staging table '{table}' has no {_options.KeyColumn} column.");
        }

        var loadedAt = tableCols.FirstOrDefault(IsLoadedAt);
        var target = string.Join(", ", cols) + (loadedAt is null ? string.Empty : ", " + loadedAt);
        var select = string.Join(", ", cols.Select(k => "X." + k)) + (loadedAt is null ? string.Empty : ", SYSDATE");

        await using var cmd = Command(c, t, $"INSERT INTO {table} ({target}) SELECT {select} FROM ({selectSql}) X");
        foreach (var (name, value) in binds)
        {
            if (selectSql.Contains(":" + name, StringComparison.Ordinal))
            {
                cmd.Parameters.Add(Param(name, value));
            }
        }

        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static OracleParameter Param(string name, object? value) => value switch
    {
        long l => new OracleParameter(name, OracleDbType.Int64) { Value = l },
        int i => new OracleParameter(name, OracleDbType.Int32) { Value = i },
        decimal d => new OracleParameter(name, OracleDbType.Decimal) { Value = d },
        string s => new OracleParameter(name, OracleDbType.NVarchar2) { Value = s },
        null => new OracleParameter(name, OracleDbType.NVarchar2) { Value = DBNull.Value },
        _ => new OracleParameter(name, value),
    };

    private static bool IsLoadedAt(string column) => string.Equals(column, "LOADED_AT", StringComparison.OrdinalIgnoreCase);

    private static string FirstLine(string? message) => (message ?? string.Empty).Split('\n')[0].Trim();

    // ------------------------------------------------------------------------------------------------
    // the source header (one row, by key)
    // ------------------------------------------------------------------------------------------------

    private sealed record SourceHeader(string? DocType, string? ActType, long? AccountId, string? DocSourceType, string? DocSourceNo, long? CompId, string? RefNum);

    private async Task<SourceHeader?> ReadSourceHeaderAsync(DbConnection c, DbTransaction t, EInvoiceSource source, long id, CancellationToken ct)
    {
        await using var cmd = Command(c, t,
            $"SELECT DOC_TYPE, ACT_TYPE, ACCOUNT_ID, DOC_SOURCE_TYPE, DOC_SOURCE_NO, COMP_ID, REF_NUM FROM ({SourceHeaderSql(source)})");
        cmd.Parameters.Add("id", OracleDbType.Int64).Value = id;
        await using var rd = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await rd.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        string? S(int i) => rd.IsDBNull(i) ? null : Convert.ToString(rd.GetValue(i));
        long? L(int i) => rd.IsDBNull(i) ? null : Convert.ToInt64(rd.GetValue(i));
        return new SourceHeader(S(0), S(1), L(2), S(3), S(4), L(5), S(6));
    }

    private static Dictionary<string, object?> Binds(long id, long nSerial, SourceHeader h, bool linesOnly)
    {
        var b = new Dictionary<string, object?> { ["id"] = id, ["ns"] = nSerial };
        if (linesOnly)
        {
            return b;
        }

        b["act"] = h.ActType;
        b["acc"] = h.AccountId;
        b["dst"] = h.DocSourceType;
        b["dsn"] = h.DocSourceNo;
        b["comp"] = h.CompId;
        b["refn"] = h.RefNum;
        return b;
    }

    // ------------------------------------------------------------------------------------------------
    // SQL - one branch of EI_FLX_SRC_HDR_V, by key
    // ------------------------------------------------------------------------------------------------

    /// <summary>EI_FLX_SRC_HDR_V for one source, filtered by the header key (:id).</summary>
    internal static string SourceHeaderSql(EInvoiceSource source) => source switch
    {
        EInvoiceSource.Service => """
            SELECT 1 AS SRC, TO_NCHAR('FM_SERVICE_HDR') AS SRC_TABLE, H.ID AS SRC_ID, 1 * 10000000000 + H.ID AS NSERIAL,
                   H.ORG_ID, H.COMP_ID, H.BRANCH_ID, TO_NCHAR(H.DOC_TYPE) AS DOC_TYPE, H.DOC_NUM, H.DOC_DATE,
                   TO_NCHAR(NVL(TO_NCHAR(H.INVOICE_NO), TO_NCHAR(H.DOC_TYPE || '-' || H.DOC_NUM))) AS INVOICE_NO,
                   TO_NCHAR(H.ACT_TYPE) AS ACT_TYPE, H.ACCOUNT_ID, H.CURRENCY_ID,
                   NVL(NULLIF(H.EXCHANGE_RATE, 0), NVL(NULLIF(H.EXCHANGE, 0), 1)) AS EXCH_RATE,
                   H.PAYMENT_TERM, H.TAX_SCOPE, TO_NCHAR(H.LPO_NO) AS LPO_NO, TO_NCHAR(H.REF_NUM) AS REF_NUM,
                   H.START_DATE, H.END_DATE, H.APPROVE_STATUS,
                   TO_NCHAR(H.DOC_SOURCE_TYPE) AS DOC_SOURCE_TYPE, TO_NCHAR(TO_CHAR(H.DOC_SOURCE_NO)) AS DOC_SOURCE_NO,
                   TO_NCHAR(H.CUST_REMARKS) AS CUST_REMARKS, H.SALESTYPE
              FROM FM_SERVICE_HDR H
             WHERE H.ID = :id
               AND NVL(H.IS_DELETED, 0) = 0
               AND UPPER(H.DOC_TYPE) NOT LIKE '%PURCHASE%'
            """,
        EInvoiceSource.Pos => """
            SELECT 2 AS SRC, TO_NCHAR('FM_POS_HDR') AS SRC_TABLE, H.ID AS SRC_ID, 2 * 10000000000 + H.ID AS NSERIAL,
                   H.ORG_ID, H.COMP_ID, H.BRANCH_ID, TO_NCHAR(H.DOC_TYPE) AS DOC_TYPE, H.DOC_NUM, H.DOC_DATE,
                   TO_NCHAR(NVL(TO_NCHAR(H.INVOICE_NO), TO_NCHAR(H.DOC_TYPE || '-' || H.DOC_NUM))) AS INVOICE_NO,
                   TO_NCHAR(H.ACT_TYPE) AS ACT_TYPE, H.ACCOUNT_ID, H.CURRENCY_ID,
                   NVL(NULLIF(H.EXCHANGE_RATE, 0), NVL(NULLIF(H.EXCHANGE, 0), 1)) AS EXCH_RATE,
                   H.PAYMENT_TERM, H.TAX_SCOPE, TO_NCHAR(H.LPO_NO) AS LPO_NO, TO_NCHAR(H.REF_NUM) AS REF_NUM,
                   H.START_DATE, H.END_DATE, H.APPROVE_STATUS,
                   TO_NCHAR(H.DOC_SOURCE_TYPE) AS DOC_SOURCE_TYPE, TO_NCHAR(TO_CHAR(H.DOC_SOURCE_NO)) AS DOC_SOURCE_NO,
                   TO_NCHAR(H.CUST_REMARKS) AS CUST_REMARKS, H.SALESTYPE
              FROM FM_POS_HDR H
             WHERE H.ID = :id
               AND NVL(H.IS_DELETED, 0) = 0
            """,
        _ => """
            SELECT 3 AS SRC, TO_NCHAR('FM_REVENUE') AS SRC_TABLE, H.ID AS SRC_ID, 3 * 10000000000 + H.ID AS NSERIAL,
                   H.ORG_ID, H.COMP_ID, H.BRANCH_ID, TO_NCHAR(H.DOC_TYPE) AS DOC_TYPE, H.DOC_NUM, H.DOC_DATE,
                   TO_NCHAR(NVL(TO_NCHAR(H.INVOICE_NO), TO_NCHAR(H.DOC_TYPE || '-' || H.DOC_NUM))) AS INVOICE_NO,
                   TO_NCHAR(H.ACT_TYPE) AS ACT_TYPE, H.ACCOUNT_ID, H.CURRENCY_ID,
                   NVL(NULLIF(H.EXCHANGE_RATE, 0), 1) AS EXCH_RATE,
                   H.PAYMENT_TERM, H.TAX_SCOPE, TO_NCHAR(H.LPO_NO) AS LPO_NO, TO_NCHAR(TO_CHAR(H.SOURCE_HDR_ID)) AS REF_NUM,
                   H.START_DATE, H.END_DATE, H.APPROVE_STATUS,
                   TO_NCHAR(H.DOC_SOURCE_TYPE) AS DOC_SOURCE_TYPE, TO_NCHAR(TO_CHAR(H.DOC_SOURCE_NUMBER)) AS DOC_SOURCE_NO,
                   TO_NCHAR(H.CUST_REMARKS) AS CUST_REMARKS, H.SALESTYPE
              FROM FM_REVENUE H
             WHERE H.ID = :id
               AND NVL(H.IS_DELETED, 0) = 0
            """,
    };

    // ------------------------------------------------------------------------------------------------
    // SQL - EI_FLX_ORDERS_DTL_V for one document (lines by HDR_ID)
    // ------------------------------------------------------------------------------------------------

    /// <summary>The columns <see cref="LinesSql"/> produces (= EI_FLX_ORDERS_DTL_V).</summary>
    internal static readonly string[] LineColumns =
    [
        "NSERIAL", "LINENO", "SRC_LINE_ID", "ITEMNAME", "ITEMDESCRIPTION", "ITEMCODE", "NQTY", "UOMCODE",
        "NAMOUNT", "ITEMNETPRICE", "ITEMGROSSPRICE", "BASEQTY", "ITEMPRICEDISCOUNT", "ITEMTAXCATEGORYCODE",
        "ITEMVATRATE", "NITEMVAT", "LINEAMOUNTAED", "EXEMPTION_CODE", "EXEMPTION_REASON",
        "PERIODSTARTDATE", "PERIODENDDATE", "DEPARTMENT_ID", "SECTION_ID",
    ];

    private static string LineBranch(EInvoiceSource source) => source switch
    {
        EInvoiceSource.Service => """
            SELECT D.ID AS SRC_LINE_ID,
                   TO_NCHAR(NVL(TO_NCHAR(S.PRINT_NAME), NVL(TO_NCHAR(D.ITEM_NAME), TO_NCHAR(S.FULL_NAME)))) AS ITEMNAME,
                   TO_NCHAR(NVL(TO_NCHAR(D.DESCRIPTION), NVL(TO_NCHAR(D.ITEM_NAME), TO_NCHAR(S.FULL_NAME)))) AS ITEMDESCRIPTION,
                   TO_NCHAR(NVL(TO_NCHAR(D.ITEM_CODE), TO_NCHAR(S.ITEM_CODE))) AS ITEMCODE,
                   NVL(NULLIF(D.QTY, 0), 1) AS QTY, D.RATE,
                   NVL(D.DISCOUNT_AMOUNT, 0) AS DISC,
                   NVL(D.NET_TAXABLE_AMT, NVL(D.QTY, 1) * NVL(D.RATE, 0) - NVL(D.DISCOUNT_AMOUNT, 0)) AS NET,
                   NVL(D.TAX_AMT, (SELECT SUM(T.TAXAMT) FROM FM_SERVICE_TAX_DTL T
                                    WHERE T.TRANS_HDR_ID = D.HDR_ID AND T.TRANS_DTL_ID = D.ID
                                      AND T.MAIN_DOC_TYPE = 'Service')) AS TAX,
                   D.DEPARTMENT_ID, D.SECTION_ID
              FROM FM_SERVICE_DTL D
              LEFT JOIN IM_SERVICE_MASTER S ON S.ID = D.ITEM_ID
             WHERE D.HDR_ID = :id
               AND NVL(D.IS_DELETED, 0) = 0
            """,
        EInvoiceSource.Pos => """
            SELECT D.ID AS SRC_LINE_ID,
                   TO_NCHAR(NVL(TO_NCHAR(S.PRINT_NAME), NVL(TO_NCHAR(D.ITEM_NAME), TO_NCHAR(S.FULL_NAME)))) AS ITEMNAME,
                   TO_NCHAR(NVL(TO_NCHAR(D.DESCRIPTION), NVL(TO_NCHAR(D.ITEM_NAME), TO_NCHAR(S.FULL_NAME)))) AS ITEMDESCRIPTION,
                   TO_NCHAR(NVL(TO_NCHAR(D.ITEM_CODE), TO_NCHAR(S.ITEM_CODE))) AS ITEMCODE,
                   NVL(NULLIF(D.QTY, 0), 1) AS QTY, D.RATE, NVL(D.DISCOUNT_AMOUNT, 0) AS DISC,
                   NVL(D.NET_TAXABLE_AMT, NVL(D.QTY, 1) * NVL(D.RATE, 0) - NVL(D.DISCOUNT_AMOUNT, 0)) AS NET,
                   D.TAX_AMT AS TAX,
                   D.DEPARTMENT_ID, D.SECTION_ID
              FROM FM_POS_DTL D
              LEFT JOIN IM_SERVICE_MASTER S ON S.ID = D.ITEM_ID
             WHERE D.HDR_ID = :id
               AND NVL(D.IS_DELETED, 0) = 0
            """,
        _ => """
            SELECT R.ID AS SRC_LINE_ID,
                   TO_NCHAR(NVL(TO_NCHAR(IT.NAME), TO_NCHAR(R.DOC_TYPE))) AS ITEMNAME,
                   TO_NCHAR(NVL(TO_NCHAR(IT.NAME), TO_NCHAR(R.DOC_TYPE))
                     || CASE WHEN R.START_DATE IS NOT NULL
                             THEN TO_NCHAR(' ' || TO_CHAR(R.START_DATE, 'DD-MM-YYYY') || ' to ' || TO_CHAR(R.END_DATE, 'DD-MM-YYYY')) END) AS ITEMDESCRIPTION,
                   TO_NCHAR(TO_CHAR(R.SALESTYPE)) AS ITEMCODE,
                   1 AS QTY, NVL(R.NET_SALE, 0) - NVL(R.TAX_VALUE, 0) AS RATE, 0 AS DISC,
                   NVL(R.NET_SALE, 0) - NVL(R.TAX_VALUE, 0) AS NET,
                   NVL(R.TAX_VALUE, 0) AS TAX,
                   CAST(NULL AS NUMBER) AS DEPARTMENT_ID, CAST(NULL AS NUMBER) AS SECTION_ID
              FROM FM_REVENUE R
              LEFT JOIN PM_INVOICE_TYPES IT ON IT.ID = R.SALESTYPE
             WHERE R.ID = :id
               AND NVL(R.IS_DELETED, 0) = 0
            """,
    };

    /// <summary>EI_FLX_ORDERS_DTL_V for one document (binds :id).</summary>
    internal static string LinesSql(EInvoiceSource source) => $"""
        WITH H AS (
        {SourceHeaderSql(source)}
        ), L AS (
        {LineBranch(source)}
        )
        SELECT H.NSERIAL,
               ROW_NUMBER() OVER (ORDER BY L.SRC_LINE_ID) AS LINENO,
               L.SRC_LINE_ID,
               SUBSTR(L.ITEMNAME, 1, 100)          AS ITEMNAME,
               SUBSTR(L.ITEMDESCRIPTION, 1, 500)   AS ITEMDESCRIPTION,
               L.ITEMCODE,
               L.QTY                               AS NQTY,
               'EA'                                AS UOMCODE,
               ROUND(L.NET, 2)                     AS NAMOUNT,
               ROUND(L.NET / L.QTY, 4)             AS ITEMNETPRICE,
               ROUND((L.NET + L.DISC) / L.QTY, 4)  AS ITEMGROSSPRICE,
               1                                   AS BASEQTY,
               ROUND(L.DISC, 2)                    AS ITEMPRICEDISCOUNT,
               CASE WHEN NVL(M.MOF_CATEGORY, 'S') IN ('E', 'O', 'Z', 'AE') THEN M.MOF_CATEGORY
                    WHEN NVL(L.TAX, 0) = 0 THEN 'Z'
                    ELSE 'S' END                   AS ITEMTAXCATEGORYCODE,
               CASE WHEN NVL(M.MOF_CATEGORY, 'S') IN ('E', 'O', 'Z', 'AE') OR NVL(L.TAX, 0) = 0 THEN 0
                    WHEN L.NET <> 0 THEN ROUND(L.TAX / L.NET * 100, 2)
                    ELSE 5 END                     AS ITEMVATRATE,
               ROUND(NVL(L.TAX, 0) * H.EXCH_RATE, 2)          AS NITEMVAT,
               ROUND((L.NET + NVL(L.TAX, 0)) * H.EXCH_RATE, 2) AS LINEAMOUNTAED,
               M.EXEMPTION_CODE, TO_NCHAR(M.EXEMPTION_REASON) AS EXEMPTION_REASON,
               H.START_DATE AS PERIODSTARTDATE, H.END_DATE AS PERIODENDDATE,
               L.DEPARTMENT_ID, L.SECTION_ID
          FROM L
         CROSS JOIN H
          LEFT JOIN EI_FLX_TAX_SCOPE_MAP M ON M.TAX_SCOPE_ID = H.TAX_SCOPE
        """;

    // ------------------------------------------------------------------------------------------------
    // SQL - EI_FLX_ORDERS_V for one document; totals from the lines just staged
    // ------------------------------------------------------------------------------------------------

    /// <summary>The columns <see cref="HeaderSql"/> produces (= EI_FLX_ORDERS_V).</summary>
    internal static readonly string[] HeaderColumns =
    [
        "NSERIAL", "SOURCE_TABLE", "SOURCE_ID", "ORG_ID", "COMP_ID", "BRANCH_ID", "DOC_TYPE", "DOC_NUM", "APPROVE_STATUS",
        "CINVNO", "DDATE", "INVOICETYPECODE", "CURRENCYCODE", "EXCHANGERATE", "TRANSACTIONTYPECODE", "DUEDATE",
        "PERIODSTARTDATE", "PERIODENDDATE", "BILLINGFREQUENCY", "PMTYPECODE", "PAYMENTTERMS", "BUYERREFERENCE",
        "PURCHASEORDERREF", "PROJECTREFERENCE", "CONTRACTREFERENCE", "SUPPORTINGDOCREF", "INVOICENOTE",
        "TOTALNETAMOUNT", "TOTALWITHOUTTAX", "NTOTALVAT", "NTOTALAMT", "PAIDAMOUNT", "ROUNDINGAMOUNT", "AMOUNTDUE",
        "TAXCATEGORYCODE", "EXEMPTIONCODE", "EXEMPTIONREASON", "CREDITNOTEREASONCODE", "PRECEDINGINVOICENO",
        "PRECEDINGINVOICEDATE", "LINECOUNT",
        "SELLERNAME", "SELLER_PEPPOLID", "SELLERADDRESS", "SELLERCITY", "SELLEREMIRATESTATE", "SELLERCOUNTRYCODE",
        "SELLERPOSTCODE", "SELLERTRN", "SELLERCONTACTEMAIL", "SELLERCONTACTPHONE", "SELLERREGISTRATIONNUMBER",
        "SELLERREGISTRATIONTYPE", "SELLERAUTHORITYNAME",
        "CCUSTNAME", "BUYER_PEPPOLID", "VATREGISTRATIONNO", "CADDRESS", "BUYERCITY", "BUYEREMIRATESTATE",
        "BUYERCOUNTRYCODE", "BUYERCONTACTEMAIL", "BUYERCONTACTPHONE", "BUYERREGISTRATIONNUMBER",
        "BUYERREGISTRATIONTYPE", "BUYERAUTHORITYNAME",
    ];

    /// <summary>The original invoice of a credit note (IBT-025 / IBT-026), one row at most.</summary>
    private static string PrecedingSql(EInvoiceSource source) => source switch
    {
        // revenue: SOURCE_HDR_ID (bound as :refn) is the original FM_REVENUE row
        EInvoiceSource.Revenue => """
            SELECT * FROM (
                SELECT TO_NCHAR(NVL(TO_NCHAR(P.INVOICE_NO), TO_NCHAR(P.DOC_TYPE || '-' || P.DOC_NUM))) AS INVOICE_NO, P.DOC_DATE
                  FROM FM_REVENUE P
                 WHERE P.ID = CASE WHEN REGEXP_LIKE(:refn, '^[0-9]+$') THEN TO_NUMBER(:refn) END
                   AND NVL(P.IS_DELETED, 0) = 0
                 ORDER BY P.ID)
             WHERE ROWNUM = 1
            """,
        // services / POS: DOC_SOURCE_TYPE + DOC_SOURCE_NO of the same source table
        _ => $"""
            SELECT * FROM (
                SELECT TO_NCHAR(NVL(TO_NCHAR(P.INVOICE_NO), TO_NCHAR(P.DOC_TYPE || '-' || P.DOC_NUM))) AS INVOICE_NO, P.DOC_DATE
                  FROM {(source == EInvoiceSource.Service ? "FM_SERVICE_HDR" : "FM_POS_HDR")} P
                 WHERE UPPER(TO_NCHAR(P.DOC_TYPE)) = UPPER(:dst)
                   AND TO_CHAR(P.DOC_NUM) = :dsn
                   AND NVL(P.IS_DELETED, 0) = 0
                   {(source == EInvoiceSource.Service ? "AND UPPER(P.DOC_TYPE) NOT LIKE '%PURCHASE%'" : string.Empty)}
                 ORDER BY P.ID)
             WHERE ROWNUM = 1
            """,
    };

    /// <summary>The lease behind a revenue invoice (project / contract), one row at most; none for services / POS.</summary>
    private static string LeaseSql(EInvoiceSource source) => source == EInvoiceSource.Revenue
        ? """
            SELECT * FROM (
                SELECT TO_NCHAR(R.DOC_TYPE) AS DOC_TYPE, R.DOC_NUM, MAX(TO_NCHAR(R.PROJECT)) AS PROJECT
                  FROM PM_RESERVATION_VM R
                 WHERE UPPER(TO_NCHAR(R.DOC_TYPE)) = UPPER(:dst)
                   AND TO_CHAR(R.DOC_NUM) = :dsn
                   AND R.COMP_ID = :comp
                 GROUP BY TO_NCHAR(R.DOC_TYPE), R.DOC_NUM)
             WHERE ROWNUM = 1
            """
        : "SELECT TO_NCHAR(NULL) AS DOC_TYPE, CAST(NULL AS NUMBER) AS DOC_NUM, TO_NCHAR(NULL) AS PROJECT FROM DUAL WHERE 1 = 0";

    /// <summary>Paid so far (revenue invoices post to FM_ACCOUNT_LEDGER as GL_REVENUE); always one row.</summary>
    private static string PaidSql(EInvoiceSource source) => source == EInvoiceSource.Revenue
        ? "SELECT SUM(NVL(AL.PAID, 0)) AS PAID FROM FM_ACCOUNT_LEDGER AL WHERE AL.DOC_MAIN_TYPE = 'GL_REVENUE' AND AL.DOC_HEADER_ID = :id"
        : "SELECT CAST(NULL AS NUMBER) AS PAID FROM DUAL";

    /// <summary>EI_FLX_ORDERS_V for one document (binds :id :ns :act :acc :dst :dsn :comp :refn).</summary>
    internal string HeaderSql(EInvoiceSource source) => $"""
        WITH H AS (
        {SourceHeaderSql(source)}
        ), T AS (
            SELECT {_options.KeyColumn} AS NSERIAL,
                   SUM(NAMOUNT)                         AS TOT_NET,
                   SUM(NITEMVAT)                        AS TOT_VAT_AED,
                   SUM(LINEAMOUNTAED)                   AS TOT_GROSS_AED,
                   MAX(ITEMTAXCATEGORYCODE)             KEEP (DENSE_RANK FIRST ORDER BY NAMOUNT DESC) AS MAIN_CAT,
                   MAX(EXEMPTION_CODE)                  AS EXEMPTION_CODE,
                   MAX(EXEMPTION_REASON)                AS EXEMPTION_REASON,
                   MIN(ITEMTAXCATEGORYCODE)             AS MIN_CAT,
                   MAX(ITEMTAXCATEGORYCODE)             AS MAX_CAT,
                   COUNT(*)                             AS LINES
              FROM {_options.LineTable}
             WHERE {_options.KeyColumn} = :ns
             GROUP BY {_options.KeyColumn}
        ), PI AS (
        {PrecedingSql(source)}
        ), RV AS (
        {LeaseSql(source)}
        ), PD AS (
        {PaidSql(source)}
        ), B AS (
            SELECT * FROM EI_FLX_BUYER_V B0
             WHERE UPPER(B0.ACT_TYPE) = UPPER(:act) AND B0.ACCOUNT_ID = :acc AND ROWNUM = 1
        )
        SELECT H.NSERIAL,
               H.SRC_TABLE                                       AS SOURCE_TABLE,
               H.SRC_ID                                          AS SOURCE_ID,
               H.ORG_ID, H.COMP_ID, H.BRANCH_ID, H.DOC_TYPE, H.DOC_NUM, H.APPROVE_STATUS,
               SUBSTR(H.INVOICE_NO, 1, 50)                       AS CINVNO,
               TRUNC(H.DOC_DATE)                                 AS DDATE,
               CASE WHEN NVL(DT.INVOICE_TYPE_CODE, '380') = '380' AND T.MIN_CAT = 'O' AND T.MAX_CAT = 'O' THEN '480'
                    ELSE NVL(DT.INVOICE_TYPE_CODE, '380') END    AS INVOICETYPECODE,
               NVL(UPPER(CUR.CODE), 'AED')                       AS CURRENCYCODE,
               H.EXCH_RATE                                       AS EXCHANGERATE,
               '0000'
                 || CASE WHEN H.SRC = 3 AND H.START_DATE IS NOT NULL AND H.END_DATE IS NOT NULL THEN '1' ELSE '0' END
                 || '00'
                 || CASE WHEN NVL(CO.ISO2, 'AE') <> 'AE' AND B.TRN IS NULL THEN '1' ELSE '0' END
                                                                 AS TRANSACTIONTYPECODE,
               TRUNC(H.DOC_DATE) + NVL((SELECT MAX(PTD.CREDIT_DAYS) FROM IM_PAYMENT_TERM_DETAIL PTD
                                         WHERE PTD.HDR_ID = H.PAYMENT_TERM AND NVL(PTD.IS_DELETED, 0) = 0),
                                       NVL(CM.CREDIT_DAYS, 0))   AS DUEDATE,
               CASE WHEN H.SRC = 3 THEN TRUNC(H.START_DATE) END AS PERIODSTARTDATE,
               CASE WHEN H.SRC = 3 THEN TRUNC(H.END_DATE)   END AS PERIODENDDATE,
               CASE WHEN H.SRC = 3 AND H.START_DATE IS NOT NULL THEN
                    CASE ROUND(MONTHS_BETWEEN(H.END_DATE + 1, H.START_DATE))
                         WHEN 1 THEN 'MTH' WHEN 3 THEN 'QTR' WHEN 6 THEN 'HYR' WHEN 12 THEN 'YRL'
                         ELSE 'OTH' END END                      AS BILLINGFREQUENCY,
               CASE WHEN UPPER(PT.PAYMENT_MODE) LIKE '%CASH%'                                  THEN '10'
                    WHEN UPPER(PT.PAYMENT_MODE) LIKE '%CH%Q%' OR UPPER(PT.PAYMENT_MODE) LIKE '%CHEQUE%' THEN '20'
                    WHEN UPPER(PT.PAYMENT_MODE) LIKE '%CARD%' OR UPPER(PT.PAYMENT_MODE) LIKE '%ONLINE%' THEN '48'
                    ELSE '30' END                                AS PMTYPECODE,
               SUBSTR(NVL(PT.DESCRIPTION, PT.TERM_CODE), 1, 200) AS PAYMENTTERMS,
               SUBSTR(H.ACCOUNT_ID, 1, 50)                       AS BUYERREFERENCE,
               SUBSTR(H.LPO_NO, 1, 50)                           AS PURCHASEORDERREF,
               SUBSTR(CASE WHEN H.SRC = 3 THEN RV.PROJECT END, 1, 50) AS PROJECTREFERENCE,
               SUBSTR(CASE WHEN H.SRC = 3 AND RV.DOC_NUM IS NOT NULL THEN TO_NCHAR(RV.DOC_TYPE || '-' || RV.DOC_NUM)
                           WHEN H.DOC_SOURCE_NO IS NOT NULL THEN TO_NCHAR(H.DOC_SOURCE_TYPE || '-' || H.DOC_SOURCE_NO) END, 1, 50)
                                                                 AS CONTRACTREFERENCE,
               SUBSTR(H.DOC_TYPE || '-' || H.DOC_NUM, 1, 100)    AS SUPPORTINGDOCREF,
               SUBSTR(H.CUST_REMARKS, 1, 500)                    AS INVOICENOTE,
               T.TOT_NET                                         AS TOTALNETAMOUNT,
               T.TOT_NET                                         AS TOTALWITHOUTTAX,
               ROUND(T.TOT_VAT_AED / H.EXCH_RATE, 2)             AS NTOTALVAT,
               ROUND(T.TOT_NET + T.TOT_VAT_AED / H.EXCH_RATE, 2) AS NTOTALAMT,
               NVL(PD.PAID, 0)                                   AS PAIDAMOUNT,
               0                                                 AS ROUNDINGAMOUNT,
               ROUND(T.TOT_NET + T.TOT_VAT_AED / H.EXCH_RATE, 2) - NVL(PD.PAID, 0) AS AMOUNTDUE,
               T.MAIN_CAT                                        AS TAXCATEGORYCODE,
               T.EXEMPTION_CODE                                  AS EXEMPTIONCODE,
               T.EXEMPTION_REASON                                AS EXEMPTIONREASON,
               CASE WHEN DT.INVOICE_TYPE_CODE = '381' THEN DT.CN_REASON_CODE END AS CREDITNOTEREASONCODE,
               CASE WHEN DT.INVOICE_TYPE_CODE = '381' THEN SUBSTR(PI.INVOICE_NO, 1, 50) END AS PRECEDINGINVOICENO,
               CASE WHEN DT.INVOICE_TYPE_CODE = '381' THEN TRUNC(PI.DOC_DATE) END            AS PRECEDINGINVOICEDATE,
               T.LINES                                           AS LINECOUNT,
               S.NAME                                            AS SELLERNAME,
               '0235:' || SUBSTR(S.TRN, 1, 10)                   AS SELLER_PEPPOLID,
               S.ADDRESS_LINE1                                   AS SELLERADDRESS,
               S.CITY                                            AS SELLERCITY,
               S.EMIRATE_CODE                                    AS SELLEREMIRATESTATE,
               S.COUNTRY_CODE                                    AS SELLERCOUNTRYCODE,
               S.POST_CODE                                       AS SELLERPOSTCODE,
               S.TRN                                             AS SELLERTRN,
               S.EMAIL                                           AS SELLERCONTACTEMAIL,
               S.PHONE                                           AS SELLERCONTACTPHONE,
               S.REG_NO                                          AS SELLERREGISTRATIONNUMBER,
               S.REG_TYPE                                        AS SELLERREGISTRATIONTYPE,
               S.AUTHORITY_NAME                                  AS SELLERAUTHORITYNAME,
               SUBSTR(B.NAME, 1, 100)                            AS CCUSTNAME,
               '0235:' || CASE WHEN LENGTH(B.TRN) = 15 THEN TO_CHAR(SUBSTR(B.TRN, 1, 10))
                               WHEN NVL(CO.ISO2, 'AE') <> 'AE' THEN '9900000099'
                               ELSE '9900000098' END             AS BUYER_PEPPOLID,
               CASE WHEN LENGTH(B.TRN) = 15 THEN TO_CHAR(B.TRN) END AS VATREGISTRATIONNO,
               SUBSTR(B.ADDRESS, 1, 100)                         AS CADDRESS,
               NVL(CI.CITY, RG.REGION)                           AS BUYERCITY,
               CASE WHEN UPPER(RG.REGION) LIKE '%DUBAI%'     THEN 'DXB'
                    WHEN UPPER(RG.REGION) LIKE '%ABU%DHABI%' THEN 'AUH'
                    WHEN UPPER(RG.REGION) LIKE '%SHARJ%'     THEN 'SHJ'
                    WHEN UPPER(RG.REGION) LIKE '%AJMAN%'     THEN 'AJM'
                    WHEN UPPER(RG.REGION) LIKE '%UMM%'       THEN 'UAQ'
                    WHEN UPPER(RG.REGION) LIKE '%RAS%'       THEN 'RAK'
                    WHEN UPPER(RG.REGION) LIKE '%FUJ%'       THEN 'FUJ'
                    WHEN NVL(CO.ISO2, 'AE') = 'AE'           THEN 'DXB'
                    ELSE SUBSTR(RG.REGION, 1, 50) END            AS BUYEREMIRATESTATE,
               NVL(UPPER(TRIM(CO.ISO2)), 'AE')                   AS BUYERCOUNTRYCODE,
               B.EMAIL                                           AS BUYERCONTACTEMAIL,
               B.PHONE                                           AS BUYERCONTACTPHONE,
               NVL(B.TRADE_LISENCE, NVL(B.EMIRATES_ID, B.PASSPORT_NO)) AS BUYERREGISTRATIONNUMBER,
               CASE WHEN B.TRADE_LISENCE IS NOT NULL THEN 'TL'
                    WHEN B.EMIRATES_ID   IS NOT NULL THEN 'EID'
                    WHEN B.PASSPORT_NO   IS NOT NULL THEN 'PAS' END AS BUYERREGISTRATIONTYPE,
               CASE WHEN B.TRADE_LISENCE IS NOT NULL THEN
                    (SELECT AM.AUTHORITY_NAME FROM EI_FLX_AUTHORITY_MAP AM
                      WHERE AM.EMIRATE_CODE = CASE WHEN UPPER(RG.REGION) LIKE '%ABU%DHABI%' THEN 'AUH'
                                                   WHEN UPPER(RG.REGION) LIKE '%SHARJ%'     THEN 'SHJ'
                                                   WHEN UPPER(RG.REGION) LIKE '%AJMAN%'     THEN 'AJM'
                                                   WHEN UPPER(RG.REGION) LIKE '%UMM%'       THEN 'UAQ'
                                                   WHEN UPPER(RG.REGION) LIKE '%RAS%'       THEN 'RAK'
                                                   WHEN UPPER(RG.REGION) LIKE '%FUJ%'       THEN 'FUJ'
                                                   ELSE 'DXB' END) END AS BUYERAUTHORITYNAME
          FROM H
          JOIN T ON T.NSERIAL = H.NSERIAL
          LEFT JOIN B ON 1 = 1
          LEFT JOIN PI ON 1 = 1
          LEFT JOIN RV ON 1 = 1
          LEFT JOIN PD ON 1 = 1
          LEFT JOIN EI_FLX_SELLER S       ON S.COMP_ID = H.COMP_ID
          LEFT JOIN FM_CUSTOMER_MASTER CM ON UPPER(H.ACT_TYPE) = 'CUSTOMER' AND CM.ID = H.ACCOUNT_ID
          LEFT JOIN FCITY CI              ON CI.CITYID = B.CITY_ID
          LEFT JOIN FREGION RG            ON RG.REGIONID = B.REGION_ID
          LEFT JOIN FCOUNTRY CO           ON CO.COUNTRYID = B.COUNTRY_ID
          LEFT JOIN OM_CURRENCY_SETUP CUR ON CUR.ID = H.CURRENCY_ID
          LEFT JOIN IM_PAYMENT_TERM PT    ON PT.ID = H.PAYMENT_TERM
          LEFT JOIN EI_FLX_DOC_TYPE_MAP DT ON DT.SRC = H.SRC AND DT.DOC_TYPE = H.DOC_TYPE
        """;
}
