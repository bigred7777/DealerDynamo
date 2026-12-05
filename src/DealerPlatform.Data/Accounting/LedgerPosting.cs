using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DealerPlatform.Data.Accounting;

/// <summary>One debit or credit; exactly one of <paramref name="Debit"/> and <paramref name="Credit"/> is positive, the other zero. Amounts have at most two decimals.</summary>
public sealed record JournalLineRequest(
    Guid AccountId, decimal Debit, decimal Credit, string? ControlNumber = null, Guid? DepartmentId = null, Guid? RooftopId = null, string? Memo = null);

/// <summary>
/// Parameters of accounting.usp_PostJournalEntry. Lines are numbered 1..n in list order.
/// <paramref name="SourceRevision"/> (ruling R15): the first posting of a source document is revision 1; after it has been reversed
/// (deal unwound, RO reopened) the corrected posting is revision 2, and so on. Revision n is accepted only when every lower
/// revision has been reversed and n is exactly one more than the highest posted (else 50013). Ignored for reversals, which
/// record the revision they undo.
/// </summary>
public sealed record PostJournalEntryRequest(
    Guid AccountingCompanyId,
    Guid SourceId,
    string SourceDocumentType,
    Guid? SourceDocumentId,
    DateOnly PostingDate,
    string Description,
    IReadOnlyList<JournalLineRequest> Lines,
    Guid? ReversesEntryId = null,
    short SourceRevision = 1);

/// <summary>The source document revision has already been posted, or the entry has already been reversed (a retry, or a race between two posters).</summary>
public sealed class DuplicatePostingException(string message, Exception inner) : Exception(message, inner);

public static class LedgerPosting
{
    public const string SourceDocumentIndex = "UX_JournalEntry_SourceDocument";
    public const string ReversalIndex = "UX_JournalEntry_ReversesEntryId";

    /// <summary>
    /// Posts a balanced journal entry through accounting.usp_PostJournalEntry inside the caller's current transaction, which a
    /// failure dooms (the server rolls it back; the caller's own rollback/dispose then completes cleanly). Validation errors
    /// surface as <see cref="SqlException"/> 50001–50007, 50012 and 50013 (source revision out of sequence); a duplicate source document
    /// revision as <see cref="DuplicatePostingException"/>.
    /// </summary>
    public static async Task<Guid> PostJournalEntryAsync(this PlatformDbContext db, PostJournalEntryRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var tx = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("PostJournalEntryAsync must run inside the caller's transaction (db.Database.BeginTransactionAsync).");

        var lines = new DataTable();
        lines.Columns.Add("LineNo", typeof(int));
        lines.Columns.Add("AccountId", typeof(Guid));
        lines.Columns.Add("Debit", typeof(decimal));
        lines.Columns.Add("Credit", typeof(decimal));
        lines.Columns.Add("ControlNumber", typeof(string));
        lines.Columns.Add("DepartmentId", typeof(Guid));
        lines.Columns.Add("RooftopId", typeof(Guid));
        lines.Columns.Add("Memo", typeof(string));
        for (var i = 0; i < req.Lines.Count; i++)
        {
            var l = req.Lines[i];
            // DECIMAL(19,2) would silently round a third decimal, which could make an unbalanced entry look balanced.
            if (decimal.Round(l.Debit, 2) != l.Debit || decimal.Round(l.Credit, 2) != l.Credit)
                throw new ArgumentException($"Line {i + 1}: ledger amounts have at most two decimals.", nameof(req));
            lines.Rows.Add(i + 1, l.AccountId, l.Debit, l.Credit,
                (object?)l.ControlNumber ?? DBNull.Value, (object?)l.DepartmentId ?? DBNull.Value,
                (object?)l.RooftopId ?? DBNull.Value, (object?)l.Memo ?? DBNull.Value);
        }

        var conn = (SqlConnection)db.Database.GetDbConnection();
        await using var cmd = new SqlCommand("accounting.usp_PostJournalEntry", conn)
        {
            CommandType = CommandType.StoredProcedure,
            Transaction = (SqlTransaction)tx.GetDbTransaction(),
        };
        if (db.Database.GetCommandTimeout() is { } timeout)
            cmd.CommandTimeout = timeout;
        cmd.Parameters.Add("@AccountingCompanyId", SqlDbType.UniqueIdentifier).Value = req.AccountingCompanyId;
        cmd.Parameters.Add("@SourceId", SqlDbType.UniqueIdentifier).Value = req.SourceId;
        cmd.Parameters.Add("@SourceDocumentType", SqlDbType.NVarChar, 40).Value = req.SourceDocumentType;
        cmd.Parameters.Add("@SourceDocumentId", SqlDbType.UniqueIdentifier).Value = (object?)req.SourceDocumentId ?? DBNull.Value;
        cmd.Parameters.Add("@PostingDate", SqlDbType.Date).Value = req.PostingDate.ToDateTime(TimeOnly.MinValue);
        cmd.Parameters.Add("@Description", SqlDbType.NVarChar, 500).Value = req.Description;
        var tvp = cmd.Parameters.Add("@Lines", SqlDbType.Structured);
        tvp.TypeName = "accounting.JournalLineInput";
        tvp.Value = lines;
        cmd.Parameters.Add("@ReversesEntryId", SqlDbType.UniqueIdentifier).Value = (object?)req.ReversesEntryId ?? DBNull.Value;
        cmd.Parameters.Add("@SourceRevision", SqlDbType.SmallInt).Value = req.SourceRevision;
        var entryId = cmd.Parameters.Add("@EntryId", SqlDbType.UniqueIdentifier);
        entryId.Direction = ParameterDirection.Output;

        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException e) when (e.Number is 2601 or 2627 && e.Message.Contains(SourceDocumentIndex, StringComparison.Ordinal))
        {
            throw new DuplicatePostingException(
                $"Source document {req.SourceDocumentType} {req.SourceDocumentId} revision {req.SourceRevision} has already been posted in this accounting company.", e);
        }
        catch (SqlException e) when (e.Number is 2601 or 2627 && e.Message.Contains(ReversalIndex, StringComparison.Ordinal))
        {
            throw new DuplicatePostingException($"Journal entry {req.ReversesEntryId} has already been reversed.", e);
        }

        return (Guid)entryId.Value;
    }
}
