using Microsoft.EntityFrameworkCore;
using Oracle.ManagedDataAccess.Client;

namespace Alkanzi.ErpServices.OracleTests;

/// <summary>
/// The ERP's transaction tables do not share one shape: most <c>HRM_*</c> tables
/// carry no <c>WORKFLOW_ID</c>, a few carry no <c>DOC_DATE</c>, <c>DOC_TYPE</c>,
/// <c>IS_DELETED</c> or <c>DIGIT_SIGNATURE</c>. The engine used to project a fixed
/// twelve-column list off every one of them, which failed those document types
/// outright — <c>ORA-00904: "WORKFLOW_ID": invalid identifier</c> when the column
/// list is explicit, or <c>ORA-50033: Unable to find specified column in result
/// set</c> once a name is read off a result set that never carried it.
/// </summary>
/// <remarks>
/// This walks the whole registry rather than a handful of known doc types,
/// because the point is exactly that the shapes vary and no fixed sample would
/// have caught it.
/// </remarks>
[Collection(ErpOracleCollection.Name)]
public class ErpApprovableTableShapeTests(ErpServicesFixture fixture)
{
    private readonly ErpServicesFixture _fixture = fixture;

    [DockerFact]
    public async Task Every_registered_transaction_table_can_be_read_whatever_columns_it_has()
    {
        await using var context = _fixture.CreateContext();
        var engine = ErpServicesFixture.EngineFor(context, org: 21, comp: 6, branch: 1);

        var connection = (OracleConnection)context.Database.GetDbConnection();
        await connection.OpenAsync();

        // One document type per distinct table — the shape is a property of the
        // table, and the registry holds thousands of rows across a hundred tables.
        var picks = new List<(string Doc, string Table)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT TABLE_NAME, MIN(DOC_TYPE) AS DOC_TYPE FROM FM_TRANSACTION_MENU " +
                "WHERE TABLE_NAME IS NOT NULL AND DOC_TYPE IS NOT NULL GROUP BY TABLE_NAME";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                picks.Add((reader.GetString(1), reader.GetString(0).Trim()));
            }
        }

        Assert.NotEmpty(picks);

        var failures = new List<string>();
        var read = 0;

        foreach (var (doc, table) in picks)
        {
            var id = await FirstIdAsync(connection, table);
            if (id is null)
            {
                // No such table, or it holds no rows / no ID — nothing this test can
                // say about the engine's column handling.
                continue;
            }

            try
            {
                await engine.GetAsync(doc, id.Value);
                read++;
            }
            catch (InvalidOperationException)
            {
                // The engine's own verdict: the table carries no approval columns at
                // all. That is a configuration fact, not the shape bug under test —
                // and it arrives as a message naming the table, not an ORA- code.
            }
            catch (Exception ex)
            {
                failures.Add($"{doc}@{table}: {ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}");
            }
        }

        Assert.True(read > 0, "no transaction table was readable — the registry query found nothing usable");
        Assert.True(failures.Count == 0, $"{failures.Count} document type(s) failed to read:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
    }

    /// <summary>A real key to read, or null when the table is unusable for this test.</summary>
    private static async Task<int?> FirstIdAsync(OracleConnection connection, string table)
    {
        if (!table.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or '#' or '.'))
        {
            return null;
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT MIN(ID) FROM {table}";
            var value = await command.ExecuteScalarAsync();
            return value is null or DBNull ? null : Convert.ToInt32(value);
        }
        catch (OracleException)
        {
            // Table or view does not exist, or has no ID column.
            return null;
        }
    }
}
