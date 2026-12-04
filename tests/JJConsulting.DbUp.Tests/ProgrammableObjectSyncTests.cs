using JJConsulting.DbUp.Configuration;
using Microsoft.Data.SqlClient;

namespace JJConsulting.DbUp.Tests;

// Cada teste usa um banco próprio num container de SQL Server compartilhado (exige Docker).
public class ProgrammableObjectSyncTests(SqlServerFixture sqlServer) : IClassFixture<SqlServerFixture>
{
    private readonly string _connectionString = sqlServer.ConnectionStringFor("Test_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void RemovedScripts_AreDroppedAndJournalCleaned()
    {
        Migrate();

        Migrate("dbo.sp_Removed.sql", "sp_RemovedWithoutSchema.sql");

        Assert.False(ObjectExists("dbo.sp_Removed"));
        Assert.False(ObjectExists("dbo.sp_RemovedWithoutSchema"));
        Assert.True(ObjectExists("dbo.sp_Kept"));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM dbo.ProgrammableObjectVersions WHERE ScriptName LIKE '%Removed%'"));
    }

    [Fact]
    public void RestoredScript_IsCreatedAgain()
    {
        Migrate();
        Migrate("dbo.sp_Removed.sql");

        Migrate();

        Assert.True(ObjectExists("dbo.sp_Removed"));
    }

    [Fact]
    public void RemovedScriptNamedLikeTable_KeepsTable()
    {
        Migrate();

        Migrate("dbo.Customer.sql");

        Assert.True(ObjectExists("dbo.Customer"));
    }

    [Fact]
    public void RevertedScript_IsReapplied()
    {
        Migrate();
        SimulateNewerVersionOfSpKeptWasApplied();

        Migrate();

        Assert.Equal(1, Scalar("EXEC dbo.sp_Kept"));
    }

    // Simula "o arquivo mudou para a versão B e foi aplicado" e depois o arquivo volta para a versão A:
    // o journal ganha uma linha mais nova com outro hash e a procedure passa a retornar 2.
    private void SimulateNewerVersionOfSpKeptWasApplied()
    {
        Execute("""
            INSERT INTO dbo.ProgrammableObjectVersions (ScriptName, ContentsHash, Applied)
            SELECT ScriptName, 'B', DATEADD(MINUTE, 1, Applied)
            FROM dbo.ProgrammableObjectVersions
            WHERE ScriptName LIKE '%.dbo.sp_Kept.sql'
            """);
        Execute("CREATE OR ALTER PROCEDURE dbo.sp_Kept AS SELECT 2 AS Value");
    }

    private void Migrate(params string[] deletedFiles)
    {
        var options = new DbUpOptions
        {
            ConnectionString = _connectionString,
            BaseNamespace = "JJConsulting.DbUp.Tests.Scripts"
        };

        DatabaseMigrator.Migrate(typeof(ProgrammableObjectSyncTests).Assembly, options,
            scriptName => !deletedFiles.Any(file => scriptName.EndsWith("." + file, StringComparison.OrdinalIgnoreCase)));
    }

    private bool ObjectExists(string name) => Scalar($"SELECT OBJECT_ID('{name}')") is not DBNull;

    private object? Scalar(string sql)
    {
        using var connection = new SqlConnection(_connectionString);
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        return command.ExecuteScalar();
    }

    private void Execute(string sql)
    {
        using var connection = new SqlConnection(_connectionString);
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }
}
