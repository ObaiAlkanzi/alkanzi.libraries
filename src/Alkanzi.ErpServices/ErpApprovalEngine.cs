using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace Alkanzi.ErpServices;

/// <inheritdoc />
/// <remarks>
/// Dispatch resolves a document type to a table through the registry, then a
/// table name to a mapped CLR type through EF's model — so a new transaction
/// table needs only to be mapped on <see cref="ErpDbContext"/>, not named here.
/// Saving runs through whatever interceptor the context carries, so approvals
/// are audit-stamped without this engine knowing about auditing.
/// </remarks>
public sealed class ErpApprovalEngine : IErpApprovalEngine
{
    // The ERP's signature key (Flexion's Consts.userSecurityKey). Must match the
    // ERP so DIGIT_SIGNATURE values verify on both sides.
    private const string EncryptionKey = "b14ca2e916";

    // Savepoint taken before the row UPDATE when the caller owns the transaction, so a
    // refused approval can undo its own work without touching theirs.
    private const string ApprovalSavepoint = "alkanzi_erp_approval";

    private readonly DbContext _context;
    private readonly IErpProcedureService _procedures;
    private readonly IErpUserProvider? _userProvider;
    private readonly IErpApprovalProcessService _process;

    /// <summary>Creates the engine over any EF context.</summary>
    /// <remarks>
    /// The context can be the host's own <see cref="DbContext"/> (e.g. the ERP's
    /// application context): the engine resolves and updates the transaction row
    /// through EF, and reads/writes the approval-infrastructure tables
    /// (FM_TRANSACTION_MENU, the workflow, log and history tables) with raw SQL on
    /// that same connection — so the host needs no package-specific entity types.
    /// <paramref name="procedures"/> is optional: when omitted, one is built over
    /// the same context. <paramref name="userProvider"/> supplies the acting user id
    /// for level authorization; when omitted, the acting user is taken as 0.
    /// <paramref name="approvalProcess"/> runs the ERP approval procedures that
    /// apply the transition; when omitted, one is built over the same context.
    /// </remarks>
    public ErpApprovalEngine(
        DbContext context,
        IErpProcedureService? procedures = null,
        IErpUserProvider? userProvider = null,
        IErpApprovalProcessService? approvalProcess = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _procedures = procedures ?? new ErpProcedureService(context);
        _userProvider = userProvider;
        _process = approvalProcess ?? new ErpApprovalProcessService(context, _procedures);
    }

    /// <inheritdoc />
    public async Task<IErpTransactionMenu?> GetMenuAsync(string docType, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(docType);

        // Resolve the registry row through APPROVAL_REVERT_PAK.GET_TRANS_WF, which
        // joins the menu to its workflow form(s). It returns one row per workflow;
        // the menu fields (TABLE_NAME, DISPLAY_NAME, MAIN_DOC_TYPE, BRANCH_ID) are the
        // same on each, so the first row carries the menu. ORG_ID / COMP_ID are not
        // returned (the engine takes tenant from the transaction row, not the menu).
        var rows = await _procedures.QueryAsync(
            "APPROVAL_REVERT_PAK.GET_TRANS_WF",
            cursorParameter: "MCURSOR",
            // Read optionally: the cursor is opened by APPROVAL_REVERT_PAK, whose shape
            // can differ between ERP databases. Only DOC_TYPE and TABLE_NAME actually
            // matter to dispatch — a package that omits the descriptive columns should
            // not fail the approval with ORA-50033.
            map: reader => new ErpMenu(
                OptionalStr(reader, "DOC_TYPE") ?? docType,
                0,
                0,
                OptionalInt(reader, "BRANCH_ID"),
                OptionalStr(reader, "TABLE_NAME"),
                OptionalStr(reader, "DISPLAY_NAME"),
                OptionalStr(reader, "MAIN_DOC_TYPE")),
            parameters: new Dictionary<string, object?> { ["DOC"] = docType },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return rows.FirstOrDefault();
    }

    /// <inheritdoc />
    public async Task<object?> GetTransactionAsync(string docType, object transId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transId);

        var menu = await GetMenuAsync(docType, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"No {nameof(FM_TRANSACTION_MENU)} row is configured for document type '{docType}'.");

        if (string.IsNullOrWhiteSpace(menu.TABLE_NAME))
        {
            throw new InvalidOperationException(
                $"Document type '{docType}' has no TABLE_NAME, so its transaction table is unknown. " +
                "Most registry rows configure numbering and workflow only, and cannot be dispatched to a transaction.");
        }

        // Read the row's approval / tenant / audit columns by table name with raw
        // SQL — no entity type, no context model. Null when missing or soft-deleted.
        return await ReadApprovableAsync(menu.TABLE_NAME!, transId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IErpApprovable?> GetAsync(string docType, object transId, CancellationToken cancellationToken = default)
    {
        var row = await GetTransactionAsync(docType, transId, cancellationToken).ConfigureAwait(false);

        if (row is null)
        {
            return null;
        }

        return row as IErpApprovable
            ?? throw new InvalidOperationException(
                $"Document type '{docType}' resolves to {row.GetType().Name}, which does not implement " +
                $"{nameof(IErpApprovable)}. That table carries no approval columns, so it cannot be approved.");
    }

    /// <inheritdoc />
    public Task<ApprovalResult> SubmitAsync(string docType, object transId, string? remarks = null, int sgId = 0, CancellationToken cancellationToken = default)
        => ApplyApprovalAsync(docType, transId, ApprovalAction.Submit, remarks: remarks, sgId: sgId, cancellationToken: cancellationToken);

    /// <inheritdoc />
    public Task<ApprovalResult> ApproveAsync(string docType, object transId, string? remarks = null, int sgId = 0, CancellationToken cancellationToken = default)
        => ApplyApprovalAsync(docType, transId, ApprovalAction.Approve, remarks: remarks, sgId: sgId, cancellationToken: cancellationToken);

    /// <inheritdoc />
    public Task<ApprovalResult> RejectAsync(string docType, object transId, string? remarks = null, int sgId = 0, CancellationToken cancellationToken = default)
        => ApplyApprovalAsync(docType, transId, ApprovalAction.Reject, remarks: remarks, sgId: sgId, cancellationToken: cancellationToken);

    /// <inheritdoc />
    public Task<ApprovalResult> ReworkAsync(string docType, object transId, int targetLevel, string? remarks = null, int sgId = 0, CancellationToken cancellationToken = default)
        => ApplyApprovalAsync(docType, transId, ApprovalAction.Rework, targetLevel, remarks: remarks, sgId: sgId, cancellationToken: cancellationToken);

    /// <inheritdoc />
    public Task<ApprovalResult> PreApproveAsync(string docType, object transId, string? remarks = null, int sgId = 0, CancellationToken cancellationToken = default)
        => ApplyApprovalAsync(docType, transId, ApprovalAction.PreApproved, remarks: remarks, sgId: sgId, cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async Task<ApprovalResult> ApplyApprovalAsync(
        string docType,
        object transId,
        ApprovalAction action,
        int targetLevel = 0,
        string? remarks = null,
        int sgId = 0,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(
                nameof(action),
                action,
                $"Not an approval action. Expected one of: {string.Join(", ", Enum.GetNames<ApprovalAction>())}.");
        }

        if (action is not ApprovalAction.Rework && targetLevel != 0)
        {
            throw new ArgumentException(
                $"{nameof(targetLevel)} applies only to {nameof(ApprovalAction.Rework)}, " +
                $"but {action} was requested with level {targetLevel}.",
                nameof(targetLevel));
        } 
        ArgumentOutOfRangeException.ThrowIfNegative(targetLevel);
        ArgumentNullException.ThrowIfNull(transId);
        #region Get the transaction & Entity row to approve
        //Get TransactionMenu row to resolve the document type to a table name, then the table name to a mapped CLR type.


        var menu = await GetMenuAsync(docType, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"No {nameof(FM_TRANSACTION_MENU)} row is configured for document type '{docType}'.");

        if (string.IsNullOrWhiteSpace(menu.TABLE_NAME))
        {
            throw new InvalidOperationException(
                $"Document type '{docType}' has no TABLE_NAME, so its transaction table is unknown. " +
                "Most registry rows configure numbering and workflow only, and cannot be dispatched to a transaction.");
        }

        // The table's actual shape drives both the read below and the UPDATE further
        // down — ERP transaction tables are not uniform, and assuming a fixed column
        // set fails whole document types. Discovered once per table and cached.
        var table = SafeTableName(menu.TABLE_NAME!);
        var columns = await ColumnsOfAsync(table, cancellationToken).ConfigureAwait(false);

        // Read the row's approval / tenant / audit columns by table name with raw
        // SQL — no entity type, no context model. Null when missing or soft-deleted.
        var row = await ReadApprovableAsync(table, transId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return ApprovalResult.NotFound(
                $"No row with key '{transId}' exists for document type '{docType}', or it is soft-deleted.");
        }
        #endregion
        var actingUser = _userProvider?.GetCurrentUserId() ?? 0;

        // Config errors (unconfigured document type, unmapped table) still throw
        // from here; a not-found / soft-deleted row comes back as null.
        //var entity = await GetTransactionAsync(docType, transId, cancellationToken).ConfigureAwait(false);


        // A terminal row (approved or rejected) accepts nothing but Rework — the
        // correction path that reopens it. Any other action is a routine "no".
        if (row.APPROVE_STATUS == (int)ApprovalAction.Approve)
        {
            return ApprovalResult.AlreadyApproved(row,
                $"The row with key '{transId}' for document type '{docType}' is already approved; " +
                $"a {action} action is not allowed.");
        } 
        if (row.APPROVE_STATUS == (int)ApprovalAction.Reject)
        {
            return ApprovalResult.AlreadyRejected(row,
                $"The row with key '{transId}' for document type '{docType}' is rejected; " +
                $"it must be reworked before a {action} action.");
        }

        // Resolve the workflow governing this transaction. A row entering the chain
        // — still at level 0, or not yet bound (WORKFLOW_ID null or 0) — is resolved
        // by document type (GET_TRANS_WF + MAP_FUN). A row already bound loads its
        // workflow directly by WORKFLOW_ID, skipping those round-trips.
        var entering = row.APPROVE_LEVEL == 0 || row.WORKFLOW_ID is null or 0;
        var workflow = entering
            ? await ResolveWorkflowAsync(docType, transId, cancellationToken).ConfigureAwait(false)
            : await LoadWorkflowAsync(row.WORKFLOW_ID!.Value, cancellationToken).ConfigureAwait(false);

        // A workflow-bound row with no workflow configured cannot be routed. Rows
        // that are approvable but not workflow-bound (e.g. a journal voucher) keep
        // moving without one.
        if (workflow is null )
        {
            return ApprovalResult.NoWorkflow(row,
                $"The row with key '{transId}' for document type '{docType}' is workflow-bound, " +
                "but no workflow is configured for it.");
        }

        // Stamp the resolved workflow id onto a row entering the chain, so every
        // later action dispatches to the same workflow. Checked before the level is
        // incremented below, so the level-0 test sees the current level.
        if (entering)
        {
            row.WORKFLOW_ID = workflow.WfId;
        }

        // Level authorization: gate the action on APPROVAL_REVERT_PAK.LVL_AUTHORIZATION
        // for the current level. A workflow is required to authorize against, so rows
        // with none (e.g. a journal voucher) are not gated. Not authorized comes back
        // as a result, not an exception.
        
        var auth = await IsAuthorizedAsync(
                workflow.WfId, row.APPROVE_LEVEL, sgId, _userProvider?.GetCurrentUserId() ?? 0,
                docType, transId, overlap: 0, cancellationToken).ConfigureAwait(false);

        if (!auth.Authorized)
        {
            return ApprovalResult.NotAuthorized(row, auth.Message);
        }

       
        int UserLevelId = row.APPROVE_LEVEL +1;
        //if (actingUser == 21)
        //{
        //    // workflow is nullable here (no workflow configured for the form), and
        //    // FinalLevel is a non-nullable int on ResolvedWorkflow — so fall back to
        //    // the ordinary one-level climb rather than forcing a jump we can't resolve.
        //    UserLevelId = workflow?.FinalLevel ?? UserLevelId;
        //}
        var level = workflow?.Levels.FirstOrDefault(l => l.LEVEL_ID == UserLevelId);
        // The level the action is taken at, before the transition moves it.
        var fromLevel = row.APPROVE_LEVEL;
        // The status is the action's own code by construction.
        row.APPROVE_STATUS = (int)action;
        row.APPROVE_LEVEL = action switch
        {
            ApprovalAction.PreApproved => row.APPROVE_LEVEL,
            ApprovalAction.Submit or ApprovalAction.Approve => UserLevelId,
            ApprovalAction.Rework => targetLevel,

            // Reject leaves the level alone, recording which level refused it.
            _ => row.APPROVE_LEVEL,
        };
        // Pre-approve runs the document type's PRE_APPROVE_REFLECT (trusted ERP config, like a
        // level's UPDATE_SENTENCE). GET_TRANS_WF does not return it, so read it from the menu.
        var preApproveReflect = action == ApprovalAction.PreApproved
            ? await PreApproveReflectAsync(docType, cancellationToken).ConfigureAwait(false)
            : null;
        string? UpdateSentence = action switch
        {
            ApprovalAction.PreApproved => preApproveReflect,
            ApprovalAction.Submit or ApprovalAction.Approve => level?.UPDATE_SENTENCE,
            // Rework back to the start resets DOC_STATUS — but only on tables that have
            // it (most approvable tables don't; naming it fails the UPDATE with ORA-00904).
            // `columns` is the table's real column set, discovered + cached above.
            ApprovalAction.Rework => targetLevel == 0
                ? (columns.Contains("DOC_STATUS") ? "DOC_STATUS = 0" : null)
                : workflow?.Levels.FirstOrDefault(l => l.LEVEL_ID == targetLevel)?.UPDATE_SENTENCE,

            // Reject leaves the level alone, recording which level refused it.
            _ => string.Empty,
        };
        // Reaching the workflow's final level completes the chain — but only a
        // climbing action gets there by approving. A Reject or Rework that sits on
        // the final level keeps its own status. A full approval stamps a digital
        // signature on the row.
        if (action is ApprovalAction.Submit or ApprovalAction.Approve
            && row.APPROVE_LEVEL >= workflow?.FinalLevel)
        {
            row.APPROVE_STATUS = (int)ApprovalAction.Approve;
            row.DIGIT_SIGNATURE = EncryptString(Convert.ToInt32(transId).ToString());
        }
      
        var id = Convert.ToInt32(transId);
        var now = DateTime.Now;
        var tenant = row as IErpTenantScoped;
        // Oracle 'DD-MON-YY', e.g. 30-JUL-26. A table with no DOC_DATE passes null
        // rather than a fabricated 01-JAN-01 the procedure would take at face value.
        var docDate = columns.Contains("DOC_DATE")
            ? row.DOC_DATE.ToString("dd-MMM-yy", CultureInfo.InvariantCulture).ToUpperInvariant()
            : null;

        // Stamp the audit columns on the transition — no EF save runs, so the engine
        // sets them and writes them in the UPDATE below.
        row.IS_UPDATED = true;
        row.UPDATED_BY = actingUser;
        row.UPDATED_AT = now;

        // Apply the transition on the row with raw SQL, run the level's UPDATE_SENTENCE,
        // drive the ERP approval procedure, and write the log — all in one transaction
        // so a procedure failure (or any exception) rolls the whole process back.
        var ownTransaction = _context.Database.CurrentTransaction is null;
        var transaction = ownTransaction
            ? await _context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;

        // When the CALLER owns the transaction the engine must not roll it back — that
        // would discard their work too. But the row UPDATE below has already happened
        // by the time the ERP procedure can report failure, so without a savepoint a
        // failed approval leaves the mutated row pending in the caller's transaction,
        // ready to be committed by whatever they do next. A savepoint undoes just the
        // engine's part. Providers that do not support savepoints degrade to the old
        // behaviour, where the caller is responsible for rolling back.
        var ambient = ownTransaction ? null : _context.Database.CurrentTransaction;
        var savepoint = false;
        if (ambient?.SupportsSavepoints == true)
        {
            await ambient.CreateSavepointAsync(ApprovalSavepoint, cancellationToken).ConfigureAwait(false);
            savepoint = true;
        }

        async Task UndoAsync()
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (savepoint)
            {
                await ambient!.RollbackToSavepointAsync(ApprovalSavepoint, cancellationToken).ConfigureAwait(false);
            }
        }

        try
        {
            // Persist the transition on the transaction table itself: the approval
            // columns, the audit columns, and the level's UPDATE_SENTENCE (trusted
            // ERP config, appended to the SET list). No entity, no SaveChanges.
            // Set only what the table has, for the same reason the read projects only
            // what it has: WORKFLOW_ID, DIGIT_SIGNATURE and the audit columns are absent
            // on plenty of approvable ERP tables, and naming one that isn't there fails
            // the whole UPDATE with ORA-00904.
            var sets = new List<string> { "APPROVE_STATUS = :p_status", "APPROVE_LEVEL = :p_level" };
            foreach (var (column, clause) in new[]
                     {
                         ("WORKFLOW_ID", "WORKFLOW_ID = :p_wf"),
                         ("DIGIT_SIGNATURE", "DIGIT_SIGNATURE = :p_sig"),
                         ("IS_UPDATED", "IS_UPDATED = 1"),
                         ("UPDATED_BY", "UPDATED_BY = :p_uby"),
                         ("UPDATED_AT", "UPDATED_AT = :p_uat"),
                     })
            {
                if (columns.Contains(column))
                {
                    sets.Add(clause);
                }
            }

            var setClause = string.Join(", ", sets);
            if (!string.IsNullOrWhiteSpace(UpdateSentence))
            {
                setClause += ", " + UpdateSentence;
            }

            await ExecSqlAsync(
                $"UPDATE {table} SET {setClause} WHERE ID = :p_id",
                command =>
                {
                    command.Parameters.Add(new OracleParameter("p_status", OracleDbType.Int32) { Value = row.APPROVE_STATUS });
                    command.Parameters.Add(new OracleParameter("p_level", OracleDbType.Int32) { Value = row.APPROVE_LEVEL });
                    if (columns.Contains("WORKFLOW_ID"))
                    {
                        command.Parameters.Add(new OracleParameter("p_wf", OracleDbType.Int32) { Value = (object?)row.WORKFLOW_ID ?? DBNull.Value });
                    }
                    if (columns.Contains("DIGIT_SIGNATURE"))
                    {
                        command.Parameters.Add(new OracleParameter("p_sig", OracleDbType.Varchar2) { Value = (object?)row.DIGIT_SIGNATURE ?? DBNull.Value });
                    }
                    if (columns.Contains("UPDATED_BY"))
                    {
                        command.Parameters.Add(new OracleParameter("p_uby", OracleDbType.Int32) { Value = actingUser });
                    }
                    if (columns.Contains("UPDATED_AT"))
                    {
                        command.Parameters.Add(new OracleParameter("p_uat", OracleDbType.Date) { Value = now });
                    }
                    command.Parameters.Add(new OracleParameter("p_id", OracleDbType.Int32) { Value = id });
                },
                cancellationToken).ConfigureAwait(false);

            // STR_QUERY is null — the engine has already applied the row above; the
            // procedure drives the workflow stack and returns 'message,flag'.
            var process = await _process.RunAsync(
                action,
                query: null,
                mainDocType: menu.MAIN_DOC_TYPE,
                docType: docType,
                transId: id,
                approveStatus: row.APPROVE_STATUS,
                userId: actingUser,
                orgId: tenant?.ORG_ID ?? 0,
                compId: tenant?.COMP_ID ?? 0,
                branchId: tenant?.BRANCH_ID ?? 0,
                docDate: docDate,
                cancellationToken).ConfigureAwait(false);

            if (!process.Success)
            {
                // Undo the row UPDATE above: the procedure refused the transition, so
                // the row must not keep the new status/level.
                await UndoAsync().ConfigureAwait(false);

                return ApprovalResult.ProcessFailed(row, process.Message);
            }

            // Record the action — approval log and trans history — inside this
            // transaction, so they commit with the approval.
            await WriteApprovalLogAsync(docType, transId, row, workflow, level, remarks, cancellationToken).ConfigureAwait(false);

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await UndoAsync().ConfigureAwait(false);

            throw;
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }

        // Hand back everything the host needs to send its own notification (e.g.
        // alkanziEmailServiceI.Post) — the engine does no email itself.
        var notification = new ApprovalNotification(
            DocType: docType,
            TransId: id,
            WorkflowId: workflow?.WfId ?? 0,
            ActingUser: actingUser,
            FromLevel: fromLevel,
            ToLevel: row.APPROVE_LEVEL,
            Status: row.APPROVE_STATUS,
            MainDocType: menu.MAIN_DOC_TYPE,
            BranchId: tenant?.BRANCH_ID ?? 0,
            DisplayName: menu.DISPLAY_NAME,
            Initiator: (row as IErpAuditable)?.CREATED_BY ?? 0,
            TransRemarks:row.REMARKS);

        return ApprovalResult.Applied(row, notification);
    }

    /// <summary>
    /// Appends this approval action to the transaction's log: the header
    /// (<see cref="SM_APPROVAL_LOGS_HEADER"/>) is created the first time the
    /// transaction is logged and flipped to approved once the row is fully
    /// approved; a <see cref="SM_APPROVAL_LOGS_DETAIL"/> row records the level and
    /// status of every action beneath it. Audit columns are stamped by the
    /// context's interceptor on save, as everywhere else in this engine.
    /// </summary>
    private async Task WriteApprovalLogAsync(
        string docType,
        object transId,
        IErpApprovable row,
        ResolvedWorkflow? workflow,
        SM_WORKFLOW_FORM_LEVELS? level,
        string? remarks,
        CancellationToken cancellationToken)
    {
        var transactionId = Convert.ToInt32(transId);
        var fullyApproved = row.APPROVE_STATUS == (int)ApprovalAction.Approve;

        // Tenant is taken from the transaction row itself when it carries the
        // columns (IErpTenantScoped) — not passed in from an ambient context. A
        // row without them logs 0 / null.
        var tenant = row as IErpTenantScoped;
        var orgId = tenant?.ORG_ID ?? 0;
        var compId = tenant?.COMP_ID ?? 0;
        var branchId = tenant?.BRANCH_ID ?? 0;
        var userId = _userProvider?.GetCurrentUserId() ?? 0;

        var now = DateTime.Now;

        // Header: one per (doc type, transaction). Created the first time, flipped to
        // approved once the row is fully approved. Raw SQL, so the host context needs
        // no package log types.
        var headers = await QuerySqlAsync(
            "SELECT ID, IS_APPROVED FROM SM_APPROVAL_LOGS_HEADER WHERE DOC_NAME = :doc AND TRANSACTION_ID = :tid",
            command =>
            {
                command.Parameters.Add(new OracleParameter("doc", OracleDbType.Varchar2) { Value = docType });
                command.Parameters.Add(new OracleParameter("tid", OracleDbType.Int32) { Value = transactionId });
            },
            reader => new { Id = Int(reader, "ID"), Approved = Int(reader, "IS_APPROVED") == 1 },
            cancellationToken).ConfigureAwait(false);

        int headerId;
        if (headers.Count == 0)
        {
            headerId = await InsertReturningIdAsync(
                "INSERT INTO SM_APPROVAL_LOGS_HEADER " +
                "(DOC_NAME, DOC_ID, FORM_ID, TRANSACTION_ID, IS_APPROVED, ORG_ID, COMP_ID, BRANCH_ID, CREATED_BY, CREATED_AT, IS_DELETED, IS_UPDATED) " +
                "VALUES (:doc, :docId, :formId, :tid, :appr, :org, :comp, :branch, :usr, :now, 0, 0) RETURNING ID INTO :id",
                command =>
                {
                    command.Parameters.Add(new OracleParameter("doc", OracleDbType.Varchar2) { Value = docType });
                    command.Parameters.Add(new OracleParameter("docId", OracleDbType.Int32) { Value = workflow?.Form.DOC_ID ?? 0 });
                    command.Parameters.Add(new OracleParameter("formId", OracleDbType.Int32) { Value = workflow?.WfId ?? 0 });
                    command.Parameters.Add(new OracleParameter("tid", OracleDbType.Int32) { Value = transactionId });
                    command.Parameters.Add(new OracleParameter("appr", OracleDbType.Int32) { Value = fullyApproved ? 1 : 0 });
                    command.Parameters.Add(new OracleParameter("org", OracleDbType.Int32) { Value = orgId });
                    command.Parameters.Add(new OracleParameter("comp", OracleDbType.Int32) { Value = compId });
                    command.Parameters.Add(new OracleParameter("branch", OracleDbType.Int32) { Value = branchId });
                    command.Parameters.Add(new OracleParameter("usr", OracleDbType.Int32) { Value = userId });
                    command.Parameters.Add(new OracleParameter("now", OracleDbType.Date) { Value = now });
                    var id = new OracleParameter("id", OracleDbType.Int32) { Direction = ParameterDirection.Output };
                    command.Parameters.Add(id);
                    return id;
                },
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            headerId = headers[0].Id;
            if (fullyApproved && !headers[0].Approved)
            {
                await ExecSqlAsync(
                    "UPDATE SM_APPROVAL_LOGS_HEADER SET IS_APPROVED = 1 WHERE ID = :id",
                    command => command.Parameters.Add(new OracleParameter("id", OracleDbType.Int32) { Value = headerId }),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        await ExecSqlAsync(
            "INSERT INTO SM_APPROVAL_LOGS_DETAIL " +
            "(HDR_ID, FROM_LEVEL, FROM_LEVEL_NAME, APPROVE_STATUS, REMARKS, ORG_ID, COMP_ID, BRANCH_ID, CREATED_BY, CREATED_AT, IS_DELETED, IS_UPDATED) " +
            "VALUES (:hdr, :lvl, :lvlName, :status, :rem, :org, :comp, :branch, :usr, :now, 0, 0)",
            command =>
            {
                command.Parameters.Add(new OracleParameter("hdr", OracleDbType.Int32) { Value = headerId });
                command.Parameters.Add(new OracleParameter("lvl", OracleDbType.Int32) { Value = row.APPROVE_LEVEL });
                command.Parameters.Add(new OracleParameter("lvlName", OracleDbType.Varchar2) { Value = (object?)level?.REMARKS ?? DBNull.Value });
                command.Parameters.Add(new OracleParameter("status", OracleDbType.Int32) { Value = row.APPROVE_STATUS });
                command.Parameters.Add(new OracleParameter("rem", OracleDbType.Varchar2) { Value = (object?)remarks ?? DBNull.Value });
                command.Parameters.Add(new OracleParameter("org", OracleDbType.Int32) { Value = orgId });
                command.Parameters.Add(new OracleParameter("comp", OracleDbType.Int32) { Value = compId });
                command.Parameters.Add(new OracleParameter("branch", OracleDbType.Int32) { Value = branchId });
                command.Parameters.Add(new OracleParameter("usr", OracleDbType.Int32) { Value = userId });
                command.Parameters.Add(new OracleParameter("now", OracleDbType.Date) { Value = now });
            },
            cancellationToken).ConfigureAwait(false);

        // Mirror the action into the ERP's history trail: ACTION = status,
        // TRANS_STATUS = level, STATUS_NAME = level name.
        await ExecSqlAsync(
            "INSERT INTO SM_TRANS_HISTORY " +
            "(DOC_TYPE, TRANS_ID, TRANS_STATUS, ACTION, STATUS_NAME, POSTED_BY, POST_DATE, IS_SUB) " +
            "VALUES (:doc, :tid, :tstatus, :action, :sname, :postedBy, :now, 0)",
            command =>
            {
                command.Parameters.Add(new OracleParameter("doc", OracleDbType.Varchar2) { Value = docType });
                command.Parameters.Add(new OracleParameter("tid", OracleDbType.Int32) { Value = transactionId });
                command.Parameters.Add(new OracleParameter("tstatus", OracleDbType.Int32) { Value = row.APPROVE_LEVEL });
                command.Parameters.Add(new OracleParameter("action", OracleDbType.Int32) { Value = row.APPROVE_STATUS });
                command.Parameters.Add(new OracleParameter("sname", OracleDbType.Varchar2) { Value = (object?)level?.REMARKS ?? DBNull.Value });
                command.Parameters.Add(new OracleParameter("postedBy", OracleDbType.Int32) { Value = userId });
                command.Parameters.Add(new OracleParameter("now", OracleDbType.Date) { Value = now });
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<TransactionWorkflow>> GetWorkflowsAsync(string docType, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(docType);

        // APPROVAL_REVERT_PAK.GET_TRANS_WF(DOC IN VARCHAR2, MCURSOR OUT SYS_REFCURSOR).
        return _procedures.QueryAsync(
            "APPROVAL_REVERT_PAK.GET_TRANS_WF",
            cursorParameter: "MCURSOR",
            // As in GetMenuAsync: only WF_ID is load-bearing. MAP_FUN and MULTI_WF are
            // read optionally, and a NULL WF_ID reads as 0 rather than throwing an
            // InvalidCastException on DBNull.
            map: reader => new TransactionWorkflow(
                WfId: OptionalInt(reader, "WF_ID") ?? 0,
                MapFunction: OptionalStr(reader, "MAP_FUN"),
                MultiWorkflow: OptionalInt(reader, "MULTI_WF") == 1),
            parameters: new Dictionary<string, object?> { ["DOC"] = docType },
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ResolvedWorkflow?> ResolveWorkflowAsync(string docType, object transId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transId);

        var workflows = await GetWorkflowsAsync(docType, cancellationToken).ConfigureAwait(false);
        if (workflows.Count == 0)
        {
            return null;
        }

        int? wfId;
        if (workflows.Count == 1)
        {
            wfId = workflows[0].WfId;
        }
        else
        {
            // Several workflows: the cursor's MAP_FUN names the function that
            // picks the one for this transaction.
            var mapFunction = workflows[0].MapFunction
                ?? throw new InvalidOperationException(
                    $"Document type '{docType}' has {workflows.Count} workflows but the cursor carried no MAP_FUN to disambiguate them.");

            wfId = await ResolveByMapFunctionAsync(mapFunction, transId, docType, cancellationToken).ConfigureAwait(false);
        }

        if (wfId is null or 0)
        {
            return null;
        }

        return await LoadWorkflowAsync(wfId.Value, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads a workflow form and its ordered levels by workflow id — the second
    /// half of resolution, reused when a row is already bound to a workflow.
    /// </summary>
    private async Task<ResolvedWorkflow?> LoadWorkflowAsync(int wfId, CancellationToken cancellationToken)
    {
        if (wfId == 0)
        {
            return null;
        }

        var forms = await QuerySqlAsync(
            "SELECT ID, DOC_ID, LAST_LEVEL FROM SM_WORKFLOW_FORMS WHERE IS_DELETED = 0 AND ID = :wf",
            command => command.Parameters.Add(new OracleParameter("wf", OracleDbType.Int32) { Value = wfId }),
            reader => new SM_WORKFLOW_FORMS
            {
                ID = Int(reader, "ID"),
                DOC_ID = Int(reader, "DOC_ID"),
                LAST_LEVEL = Int(reader, "LAST_LEVEL"),
            },
            cancellationToken).ConfigureAwait(false);

        var form = forms.FirstOrDefault();
        if (form is null)
        {
            return null;
        }

        // IS_DELETED matters here. Reconfiguring a workflow level soft-deletes the old
        // row and inserts a new one, so a form can hold two rows for the same LEVEL_ID
        // — the live one carrying UPDATE_SENTENCE and the retired one carrying NULL.
        // Without this filter the caller's FirstOrDefault(LEVEL_ID == n) could pick the
        // retired row, and the transition would silently skip DOC_STATUS.
        //
        // The secondary sort is defensive: where a form genuinely has two live rows for
        // one level, prefer the one that actually carries an UPDATE_SENTENCE, then the
        // newest, so the pick is deterministic rather than whatever order Oracle returns.
        var levels = await QuerySqlAsync(
            "SELECT LEVEL_ID, UPDATE_SENTENCE, REMARKS FROM SM_WORKFLOW_FORM_LEVELS " +
            "WHERE FORM_ID = :wf AND (IS_DELETED IS NULL OR IS_DELETED != 1) " +
            "ORDER BY LEVEL_ID, CASE WHEN UPDATE_SENTENCE IS NULL THEN 1 ELSE 0 END, ID DESC",
            command => command.Parameters.Add(new OracleParameter("wf", OracleDbType.Int32) { Value = wfId }),
            reader => new SM_WORKFLOW_FORM_LEVELS
            {
                FORM_ID = wfId,   // all rows belong to this form (the query's filter)
                LEVEL_ID = Int(reader, "LEVEL_ID"),
                UPDATE_SENTENCE = Str(reader, "UPDATE_SENTENCE"),
                REMARKS = Str(reader, "REMARKS"),
            },
            cancellationToken).ConfigureAwait(false);

        return new ResolvedWorkflow(wfId, form.LAST_LEVEL, form, levels);
    }

    /// <summary>
    /// Calls <c>APPROVAL_REVERT_PAK.LVL_AUTHORIZATION</c> to decide whether the
    /// acting user may act on a transaction at a level. The function returns
    /// <c>'flag,message'</c> — flag <c>1</c> authorized, <c>0</c> not.
    /// </summary>
    /// <remarks>
    /// The routine name is a fixed literal (not caller input); every argument is
    /// bound as a parameter.
    /// </remarks>
    private async Task<(bool Authorized, string Message)> IsAuthorizedAsync(
        int wfId, int transLevel, int sgId, int userId, string docType, object transId, int overlap, CancellationToken cancellationToken)
    {
        var raw = await _procedures.ExecuteAsync(
            "SELECT APPROVAL_REVERT_PAK.LVL_AUTHORIZATION(:p_wf, :p_lvl, :p_sg, :p_usr, :p_overlap, :p_doc, :p_trans) FROM DUAL",
            async command =>
            {
                var oracle = (OracleCommand)command;
                oracle.BindByName = true;
                oracle.Parameters.Add(new OracleParameter("p_wf", OracleDbType.Int32) { Value = wfId });
                oracle.Parameters.Add(new OracleParameter("p_lvl", OracleDbType.Int32) { Value = transLevel });
                oracle.Parameters.Add(new OracleParameter("p_sg", OracleDbType.Int32) { Value = sgId });
                oracle.Parameters.Add(new OracleParameter("p_usr", OracleDbType.Int32) { Value = userId });
                oracle.Parameters.Add(new OracleParameter("p_overlap", OracleDbType.Int32) { Value = overlap });
                oracle.Parameters.Add(new OracleParameter("p_doc", OracleDbType.Varchar2) { Value = docType });
                oracle.Parameters.Add(new OracleParameter("p_trans", OracleDbType.Int32) { Value = Convert.ToInt32(transId) });

                var result = await oracle.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return result is null or DBNull ? null : result.ToString();
            },
            CommandType.Text,
            cancellationToken).ConfigureAwait(false);

        // Expect 'flag,message'; treat anything else as not authorized.
        var parts = (raw ?? "0,No authorization result").Split(',', 2);
        var authorized = parts[0].Trim() == "1";
        var message = parts.Length > 1 ? parts[1].Trim() : string.Empty;
        return (authorized, message);
    }

    /// <summary>
    /// Calls the ERP mapping function named by the cursor's <c>MAP_FUN</c> —
    /// <c>SELECT fn(transId, docType) FROM DUAL</c> — to pick a single workflow.
    /// </summary>
    /// <remarks>
    /// The function name is interpolated because a routine name cannot be a bind
    /// parameter; it comes from ERP configuration (the cursor), not from a caller,
    /// so it is not an injection vector. The arguments are bound.
    /// </remarks>
    private Task<int?> ResolveByMapFunctionAsync(string mapFunction, object transId, string docType, CancellationToken cancellationToken)
        => _procedures.ExecuteAsync(
            $"SELECT {mapFunction}(:p_id, :p_doc) FROM DUAL",
            async command =>
            {
                var oracle = (OracleCommand)command;
                oracle.BindByName = true;
                oracle.Parameters.Add(new OracleParameter("p_id", OracleDbType.Int32) { Value = Convert.ToInt32(transId) });
                oracle.Parameters.Add(new OracleParameter("p_doc", OracleDbType.Varchar2) { Value = docType });

                var result = await oracle.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return result is null or DBNull ? (int?)null : Convert.ToInt32(result);
            },
            CommandType.Text,
            cancellationToken);

    /// <summary>
    /// Produces the digital signature stamped on a fully approved row — AES over
    /// the text, keyed the same way the ERP does so the signature verifies on both
    /// sides. The SHA1 / 1000-iteration derivation and salt match the ERP's scheme.
    /// </summary>
    private static string EncryptString(string clearText)
    {
        var clearBytes = Encoding.Unicode.GetBytes(clearText);
        var salt = new byte[] { 0x49, 0x76, 0x61, 0x6e, 0x20, 0x4d, 0x65, 0x64, 0x76, 0x65, 0x64, 0x65, 0x76 };

        // 48 bytes = 32-byte key + 16-byte IV, taken in that order — the same bytes
        // the ERP's Rfc2898DeriveBytes(GetBytes(32) then GetBytes(16)) produced.
        var derived = Rfc2898DeriveBytes.Pbkdf2(EncryptionKey, salt, 1000, HashAlgorithmName.SHA1, 48);

        using var encryptor = Aes.Create();
        encryptor.Key = derived[..32];
        encryptor.IV = derived[32..];

        using var ms = new MemoryStream();
        using (var cs = new CryptoStream(ms, encryptor.CreateEncryptor(), CryptoStreamMode.Write))
        {
            cs.Write(clearBytes, 0, clearBytes.Length);
        }

        return Convert.ToBase64String(ms.ToArray());
    }

    /// <summary>
    /// Reads a transaction row's approval / tenant / audit columns by table name.
    /// Returns null when the row is missing or soft-deleted. The column set is the
    /// standard one every approvable table carries — no entity type required.
    /// </summary>
    private async Task<RawApprovable?> ReadApprovableAsync(string tableName, object transId, CancellationToken cancellationToken)
    {
        var table = SafeTableName(tableName);
        var columns = await ColumnsOfAsync(table, cancellationToken).ConfigureAwait(false);

        // Only project what the table actually has. ERP transaction tables are far
        // from uniform — most HRM_* tables carry no WORKFLOW_ID, a few carry no
        // DOC_DATE / DOC_TYPE / IS_DELETED / DIGIT_SIGNATURE — and a fixed column list
        // fails the whole approval with ORA-00904 (or ORA-50033 once a name is read
        // off a result set that never carried it). Absent columns simply read as
        // their default.
        var projected = ApprovableColumns.Where(columns.Contains).ToArray();
        var rows = await QuerySqlAsync(
            $"SELECT {string.Join(", ", projected)} FROM {table} WHERE ID = :id",
            command => command.Parameters.Add(new OracleParameter("id", OracleDbType.Int32) { Value = Convert.ToInt32(transId) }),
            reader => new RawApprovable
            {
                APPROVE_STATUS = Int(reader, "APPROVE_STATUS"),
                APPROVE_LEVEL = Int(reader, "APPROVE_LEVEL"),
                WORKFLOW_ID = columns.Contains("WORKFLOW_ID") && !IsNull(reader, "WORKFLOW_ID") ? Int(reader, "WORKFLOW_ID") : null,
                DIGIT_SIGNATURE = columns.Contains("DIGIT_SIGNATURE") ? Str(reader, "DIGIT_SIGNATURE") : null,
                DOC_DATE = columns.Contains("DOC_DATE") ? Date(reader, "DOC_DATE") : default,
                REMARKS = columns.Contains("REMARKS") ? Str(reader, "REMARKS") : null,
                DOC_TYPE = columns.Contains("DOC_TYPE") ? Str(reader, "DOC_TYPE") : null,
                ORG_ID = columns.Contains("ORG_ID") ? Int(reader, "ORG_ID") : 0,
                COMP_ID = columns.Contains("COMP_ID") ? Int(reader, "COMP_ID") : 0,
                BRANCH_ID = columns.Contains("BRANCH_ID") ? Int(reader, "BRANCH_ID") : 0,
                CREATED_BY = columns.Contains("CREATED_BY") ? Int(reader, "CREATED_BY") : 0,
                IS_DELETED = columns.Contains("IS_DELETED") && !IsNull(reader, "IS_DELETED") && Int(reader, "IS_DELETED") == 1,
            },
            cancellationToken).ConfigureAwait(false);

        var row = rows.FirstOrDefault();
        return row is { IS_DELETED: true } ? null : row;
    }

    // The approval / tenant / audit columns the engine reads off a transaction row,
    // in projection order. Every one is optional except the two the guard below
    // requires.
    private static readonly string[] ApprovableColumns =
    [
        "APPROVE_STATUS", "APPROVE_LEVEL", "WORKFLOW_ID", "DIGIT_SIGNATURE", "DOC_DATE",
        "REMARKS", "DOC_TYPE", "ORG_ID", "COMP_ID", "BRANCH_ID", "CREATED_BY", "IS_DELETED",
    ];

    // Without these there is no row to key on and nothing to move, so the table
    // cannot be approved at all — say so instead of letting Oracle complain about
    // one column at a time.
    private static readonly string[] RequiredApprovableColumns = ["ID", "APPROVE_STATUS", "APPROVE_LEVEL"];

    // Column sets are a property of the schema, not of a request, so they are
    // discovered once per (database, table) and reused. Keyed by data source so a
    // process talking to two ERPs does not share one catalogue.
    private static readonly ConcurrentDictionary<string, HashSet<string>> ColumnCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The columns a transaction table exposes, as the session sees them — so
    /// synonyms and views resolve the same way the engine's own SQL will.
    /// </summary>
    private async Task<HashSet<string>> ColumnsOfAsync(string tableName, CancellationToken cancellationToken)
    {
        var source = _context.Database.GetDbConnection().DataSource ?? string.Empty;
        var key = $"{source}|{tableName}";
        if (ColumnCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        List<string> names;
        try
        {
            names = await _procedures.ExecuteAsync($"SELECT * FROM {tableName} WHERE 1 = 0", async command =>
            {
                await using var reader = await ((OracleCommand)command).ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var found = new List<string>(reader.FieldCount);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    found.Add(reader.GetName(i));
                }

                return found;
            }, CommandType.Text, cancellationToken).ConfigureAwait(false);
        }
        catch (OracleException ex)
        {
            throw new InvalidOperationException(
                $"Transaction table '{tableName}' cannot be described ({ex.Message.Split('\n')[0].Trim()}). " +
                "Its FM_TRANSACTION_MENU.TABLE_NAME does not name a table, view or synonym this connection can see.", ex);
        }

        var columns = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var missing = RequiredApprovableColumns.Where(c => !columns.Contains(c)).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"Transaction table '{tableName}' is missing {string.Join(", ", missing)}, so it cannot be approved. " +
                "An approvable table needs an ID key and the APPROVE_STATUS / APPROVE_LEVEL columns.");
        }

        ColumnCache[key] = columns;
        return columns;
    }

    // TABLE_NAME comes from ERP config and is interpolated into SQL, so it must be a
    // plain identifier — live data has rows whose TABLE_NAME carries stray quotes and
    // tabs. Rejecting them keeps the interpolation from building broken (or
    // injectable) SQL.
    private static string SafeTableName(string tableName)
    {
        var trimmed = tableName.Trim();
        if (trimmed.Length == 0 || !trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or '#' or '.'))
        {
            throw new InvalidOperationException(
                $"'{tableName}' is not a usable table name. FM_TRANSACTION_MENU.TABLE_NAME must be a plain Oracle identifier.");
        }

        return trimmed;
    }

    private static DateTime Date(DbDataReader reader, string column)
    {
        var i = Ordinal(reader, column);
        return reader.IsDBNull(i) ? default : Convert.ToDateTime(reader.GetValue(i));
    }

    // A transaction row's approval state, read by raw SQL — implements the approval,
    // workflow, audit and tenant contracts so results/notifications carry it, with no
    // entity type. Audit columns are stamped on the transition and written back.
    private sealed class RawApprovable : IErpApprovable, IErpWorkflowBound, IErpAuditable, IErpTenantScoped
    {
        public int? WORKFLOW_ID { get; set; }
        public int APPROVE_STATUS { get; set; }
        public int APPROVE_LEVEL { get; set; }
        public string? DIGIT_SIGNATURE { get; set; }
        public DateTime DOC_DATE { get; set; }
        public string? REMARKS { get; set; }
        public string? DOC_TYPE { get; set; }

        public int ORG_ID { get; set; }
        public int COMP_ID { get; set; }
        public int BRANCH_ID { get; set; }

        public bool? IS_UPDATED { get; set; }
        public bool? IS_DELETED { get; set; }
        public int CREATED_BY { get; set; }
        public int? UPDATED_BY { get; set; }
        public int? DELETED_BY { get; set; }
        public DateTime CREATED_AT { get; set; }
        public DateTime? UPDATED_AT { get; set; }
        public DateTime? DELETED_AT { get; set; }
    }

    // --- Raw-SQL access to the approval-infrastructure tables. Routed through the
    // --- procedure service, which runs on the context's connection and enlists in
    // --- its ambient transaction — so these share the engine's unit of work.

    // FM_TRANSACTION_MENU.PRE_APPROVE_REFLECT of a document type (null when empty / missing).
    // Read optionally: a database without the column pre-approves with no update sentence.
    private async Task<string?> PreApproveReflectAsync(string docType, CancellationToken cancellationToken)
    {
        try
        {
            var rows = await QuerySqlAsync(
                "SELECT MAX(PRE_APPROVE_REFLECT) PRE_APPROVE_REFLECT FROM FM_TRANSACTION_MENU WHERE NVL(IS_DELETED, 0) = 0 AND DOC_TYPE = :doc",
                command => command.Parameters.Add(new OracleParameter("doc", OracleDbType.Varchar2) { Value = docType }),
                reader => OptionalStr(reader, "PRE_APPROVE_REFLECT"),
                cancellationToken).ConfigureAwait(false);
            var v = rows.FirstOrDefault();
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }
        catch (OracleException)
        {
            return null;
        }
    }

    private Task<List<T>> QuerySqlAsync<T>(
        string sql, Action<OracleCommand> bind, Func<DbDataReader, T> map, CancellationToken cancellationToken)
        => _procedures.ExecuteAsync(sql, async command =>
        {
            var oracle = (OracleCommand)command;
            oracle.BindByName = true;
            bind(oracle);

            var results = new List<T>();
            await using var reader = await oracle.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(map(reader));
            }

            return results;
        }, CommandType.Text, cancellationToken);

    private Task<int> ExecSqlAsync(string sql, Action<OracleCommand> bind, CancellationToken cancellationToken)
        => _procedures.ExecuteAsync(sql, async command =>
        {
            var oracle = (OracleCommand)command;
            oracle.BindByName = true;
            bind(oracle);
            return await oracle.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, CommandType.Text, cancellationToken);

    private Task<int> InsertReturningIdAsync(
        string sql, Func<OracleCommand, OracleParameter> bind, CancellationToken cancellationToken)
        => _procedures.ExecuteAsync(sql, async command =>
        {
            var oracle = (OracleCommand)command;
            oracle.BindByName = true;
            var idParam = bind(oracle);
            await oracle.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return idParam.Value is OracleDecimal d ? d.ToInt32() : Convert.ToInt32(idParam.Value);
        }, CommandType.Text, cancellationToken);

    private static bool IsNull(DbDataReader reader, string column)
        => reader.IsDBNull(Ordinal(reader, column));

    private static string? Str(DbDataReader reader, string column)
    {
        var i = Ordinal(reader, column);
        return reader.IsDBNull(i) ? null : reader.GetValue(i)?.ToString();
    }

    private static int Int(DbDataReader reader, string column)
    {
        var i = Ordinal(reader, column);
        return reader.IsDBNull(i) ? 0 : Convert.ToInt32(reader.GetValue(i));
    }

    // --- Optional reads, for result sets whose shape the engine does not author:
    // --- the REF CURSORs opened by APPROVAL_REVERT_PAK. An absent column reads as
    // --- null rather than throwing, so a package that carries fewer columns than
    // --- this one expects degrades instead of failing the approval outright.

    private static string? OptionalStr(DbDataReader reader, string column)
    {
        var i = TryOrdinal(reader, column);
        return i < 0 || reader.IsDBNull(i) ? null : reader.GetValue(i)?.ToString();
    }

    private static int? OptionalInt(DbDataReader reader, string column)
    {
        var i = TryOrdinal(reader, column);
        return i < 0 || reader.IsDBNull(i) ? null : Convert.ToInt32(reader.GetValue(i));
    }

    private static int TryOrdinal(DbDataReader reader, string column)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (string.Equals(reader.GetName(i), column, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// <see cref="DbDataReader.GetOrdinal"/>, but naming the column and the result
    /// set when it is not there.
    /// </summary>
    /// <remarks>
    /// ODP.NET reports a missing column as a bare
    /// <c>ORA-50033: Unable to find specified column in result set</c>
    /// (an <see cref="IndexOutOfRangeException"/>, not an
    /// <see cref="OracleException"/>) with no hint as to which column or which
    /// query — which is unusable when the cause is a REF CURSOR whose shape drifted
    /// between environments. Say what was asked for and what actually came back.
    /// </remarks>
    private static int Ordinal(DbDataReader reader, string column)
    {
        try
        {
            return reader.GetOrdinal(column);
        }
        catch (IndexOutOfRangeException ex)
        {
            var actual = new string[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                actual[i] = reader.GetName(i);
            }

            throw new InvalidOperationException(
                $"Column '{column}' is not in the result set, which carried: {string.Join(", ", actual)}. " +
                "The query or cursor does not have the shape this engine expects — check the ERP schema " +
                "or the APPROVAL_REVERT_PAK package on this database.", ex);
        }
    }

    // Registry row read via raw SQL; implements the menu contract so the engine
    // consumes it without any package entity type.
    private sealed record ErpMenu(
        string DOC_TYPE, int ORG_ID, int COMP_ID, int? BRANCH_ID,
        string? TABLE_NAME, string? DISPLAY_NAME, string? MAIN_DOC_TYPE) : IErpTransactionMenu;
}
