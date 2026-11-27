namespace Alkanzi.ErpServices.EInvoice;

/// <summary>
/// Stages one Flexion sales document for UAE e-invoicing (SMARTeIS / PINT AE): reads
/// the source header and its lines <b>by ID</b> and writes the standard e-invoice
/// staging rows (header + lines) the SMARTeIS mapper reads.
/// </summary>
/// <remarks>
/// Replaces the <c>PR_LOAD_E_INVOICE_FLX</c> procedure, which copied the invoice out of
/// the all-invoices views (<c>EI_FLX_ORDERS_V</c> / <c>EI_FLX_ORDERS_DTL_V</c>) and so had
/// to total every invoice's lines to stage one. The service produces the same columns with
/// the same expressions, but:
/// <list type="bullet">
/// <item>reads the source header and lines by their key (index), one source table only;</item>
/// <item>inserts the lines first and calculates the header totals from those staged lines;</item>
/// <item>looks up "paid so far", the lease project and the original invoice of a credit note
/// for this one document only.</item>
/// </list>
/// The code maps (<c>EI_FLX_SELLER</c>, <c>EI_FLX_TAX_SCOPE_MAP</c>, <c>EI_FLX_DOC_TYPE_MAP</c>,
/// <c>EI_FLX_AUTHORITY_MAP</c>) and the buyer view (<c>EI_FLX_BUYER_V</c>) are still read from
/// the database, so the mapping is maintained there as before.
/// </remarks>
public interface IErpEInvoiceStagingService
{
    /// <summary>
    /// Stages one document: header + lines into the staging tables, in one transaction
    /// (the caller's, when the context already has one open — then it is not committed here).
    /// </summary>
    /// <param name="request">Source table + document ID (+ optional DocType check, reload).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The outcome. An invoice that is already staged is not staged again
    /// (<see cref="EInvoiceStagingResult.AlreadyStaged"/>) unless <see cref="EInvoiceStageRequest.Reload"/> is set.
    /// </returns>
    /// <exception cref="EInvoiceStagingException">
    /// Unknown source table, the document does not exist / is deleted / is a purchase,
    /// its DocType does not match, or it has no lines. The message is safe to show.
    /// </exception>
    Task<EInvoiceStagingResult> StageAsync(EInvoiceStageRequest request, CancellationToken cancellationToken = default);

    /// <summary>Removes the staged header + lines of one document. Returns the header rows deleted (0 or 1).</summary>
    Task<int> UnstageAsync(long nSerial, CancellationToken cancellationToken = default);
}

/// <summary>The three Flexion sales sources. The value is the NSERIAL prefix.</summary>
public enum EInvoiceSource
{
    /// <summary><c>FM_SERVICE_HDR</c> / <c>FM_SERVICE_DTL</c> (service sales; purchases excluded).</summary>
    Service = 1,

    /// <summary><c>FM_POS_HDR</c> / <c>FM_POS_DTL</c> (POS sales).</summary>
    Pos = 2,

    /// <summary><c>FM_REVENUE</c> (lease / revenue invoices — one line per invoice).</summary>
    Revenue = 3,
}

/// <summary>What to stage.</summary>
/// <param name="SourceTable"><c>FM_SERVICE_HDR</c>, <c>FM_POS_HDR</c> or <c>FM_REVENUE</c> (case-insensitive).</param>
/// <param name="Id">The header ID in that table.</param>
/// <param name="DocType">
/// Optional: the document's DOC_TYPE as the caller knows it. When given it must match the
/// row (case-insensitive), so a wrong ID / table pair is refused instead of staged.
/// </param>
/// <param name="Reload">Delete the staged copy first and take the document again from its source.</param>
public sealed record EInvoiceStageRequest(string SourceTable, long Id, string? DocType = null, bool Reload = false);

/// <summary>The outcome of <see cref="IErpEInvoiceStagingService.StageAsync"/>.</summary>
/// <param name="NSerial">Staging key: source × 10,000,000,000 + ID.</param>
/// <param name="Source">The source the document came from.</param>
/// <param name="SourceId">The header ID in the source table.</param>
/// <param name="AlreadyStaged">True when it was already staged and nothing was written.</param>
/// <param name="HeaderRows">Header rows now staged (1).</param>
/// <param name="LineRows">Line rows now staged.</param>
/// <param name="UnfilledColumns">
/// Staging-table columns this service does not produce (they stay NULL) — a column added to
/// the staging table later that the mapping does not know yet. Empty when everything is filled.
/// </param>
/// <param name="Message">A short note for the screen.</param>
public sealed record EInvoiceStagingResult(
    long NSerial,
    EInvoiceSource Source,
    long SourceId,
    bool AlreadyStaged,
    int HeaderRows,
    int LineRows,
    IReadOnlyList<string> UnfilledColumns,
    string Message);

/// <summary>A staging failure whose message is safe to show (no SQL, no connection details).</summary>
public sealed class EInvoiceStagingException : Exception
{
    /// <summary>Creates the exception.</summary>
    public EInvoiceStagingException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Where the staged rows go.</summary>
public sealed class EInvoiceStagingOptions
{
    /// <summary>Staged header table. Default <c>EI_FLX_ORDERS</c>.</summary>
    public string HeaderTable { get; set; } = "EI_FLX_ORDERS";

    /// <summary>Staged line table. Default <c>EI_FLX_ORDERS_DTL</c>.</summary>
    public string LineTable { get; set; } = "EI_FLX_ORDERS_DTL";

    /// <summary>Key column of both tables. Default <c>NSERIAL</c>.</summary>
    public string KeyColumn { get; set; } = "NSERIAL";

    /// <summary>Per-statement command timeout in seconds. Default 120.</summary>
    public int CommandTimeoutSeconds { get; set; } = 120;

    /// <summary>Source table name → <see cref="EInvoiceSource"/>; null when it is not one of the three.</summary>
    public static EInvoiceSource? SourceOf(string? table) => (table ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "FM_SERVICE_HDR" => EInvoiceSource.Service,
        "FM_POS_HDR" => EInvoiceSource.Pos,
        "FM_REVENUE" => EInvoiceSource.Revenue,
        _ => null,
    };

    /// <summary>NSERIAL of a document: source × 10,000,000,000 + ID.</summary>
    public static long NSerialOf(EInvoiceSource source, long id) => (long)source * 10_000_000_000L + id;

    /// <summary>Splits an NSERIAL back into source + ID; null when the prefix is not 1, 2 or 3.</summary>
    public static (EInvoiceSource Source, long Id)? Split(long nSerial)
    {
        var prefix = nSerial / 10_000_000_000L;
        var id = nSerial % 10_000_000_000L;
        return prefix is >= 1 and <= 3 && id > 0 ? ((EInvoiceSource)prefix, id) : null;
    }
}
