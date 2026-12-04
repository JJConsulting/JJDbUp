using JJConsulting.DbUp.Configuration;
using Microsoft.Data.SqlClient;

namespace JJConsulting.DbUp;

// Roda sempre, antes de o DbUpX aplicar os objetos programáveis:
// - arquivo de script apagado -> objeto dropado e linhas do script apagadas do journal;
// - journal fica só com a linha mais recente de cada script, para o git revert funcionar.
internal static class ProgrammableObjectSynchronizer
{
    // Tipos que podem ser dropados, na ordem do drop: triggers, procedures e views podem usar functions.
    private static readonly string[] DropOrder = ["TR", "P", "V", "FN", "IF", "TF"];

    public static void Synchronize(DbUpOptions options, HashSet<string> currentScripts)
    {
        using var connection = new SqlConnection(options.ConnectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();

        var journal = Quote(options.Schema) + "." + Quote(options.ProgrammableObjectJournal);

        // Banco novo: o journal ainda não existe, então não há nada a sincronizar.
        if (ReadValue(transaction, "SELECT OBJECT_ID(@value, 'U')", journal) == null)
            return;

        //Compara com DLL para ver quais arquivos foram excluidos
        var removedScripts = ReadScriptNames(transaction, journal)
            .Where(scriptName => !currentScripts.Contains(scriptName))
            .ToList();

        var objectsToDrop = new List<(string Name, string Type)>();
        foreach (var scriptName in removedScripts)
        {
            //Busca e deleta do journal (tabela de controle de versões)
            var databaseObject = FindObject(transaction, options, scriptName);
            if (databaseObject != null)
                objectsToDrop.Add(databaseObject.Value);

            Execute(transaction, $"DELETE FROM {journal} WHERE ScriptName = @value", scriptName);
        }

        foreach (var (name, type) in objectsToDrop.OrderBy(item => Array.IndexOf(DropOrder, item.Type)))
        {
            // IF EXISTS: dois arquivos apagados podem apontar para o mesmo objeto.
            // Deleta o programable object do banco, verificando se existe (IF EXISTS).
            Execute(transaction, $"DROP {DropKeyword(type)} IF EXISTS {name}");
            Log($"{name} dropped: its script file was removed.");
        }

        KeepOnlyLatestJournalRows(transaction, journal);

        transaction.Commit();
    }

    // O journal guarda o nome do recurso, por exemplo
    // "Danone.Orders.Migrations.Database.ProgrammableObjects.Procedures.oms.SP_X.sql".
    // Pela convenção, o fim desse texto é o nome do objeto. Como as pastas também viram pontos,
    // o penúltimo trecho pode ser o schema ("oms") ou uma pasta ("Procedures"). Por isso a busca tenta
    // primeiro [penúltimo].[último] e depois [Schema configurado].[último].
    private static (string Name, string Type)? FindObject(SqlTransaction transaction, DbUpOptions options, string scriptName)
    {
        var parts = scriptName[..^".sql".Length].Split('.');

        var candidates = new List<string>();
        if (parts.Length >= 2)
            candidates.Add(Quote(parts[^2]) + "." + Quote(parts[^1]));
        candidates.Add(Quote(options.Schema) + "." + Quote(parts[^1]));

        foreach (var name in candidates)
        {
            var type = ReadValue(transaction, "SELECT type FROM sys.objects WHERE object_id = OBJECT_ID(@value)", name);
            if (type == null)
                continue;

            if (DropOrder.Contains(type))
                return (name, type);

            Log($"{name} kept: it is not a procedure, view, function or trigger.");
            return null;
        }

        Log($"no object found for the removed script {scriptName}.");
        return null;
    }

    // O DbUpX considera um script executado quando QUALQUER linha do journal tem o nome e o hash atual
    // dele, e não só a linha mais recente. Assim, depois de "versão A, depois versão B, depois de volta
    // para A" (git revert, troca de branch), a versão A nunca rodaria de novo e o banco ficaria com a B.
    // Manter só a linha mais recente de cada script faz a versão antiga contar como "não executada".
    private static void KeepOnlyLatestJournalRows(SqlTransaction transaction, string journal)
    {
        Execute(transaction, $"""
            WITH Versions AS (
                SELECT ROW_NUMBER() OVER (PARTITION BY ScriptName ORDER BY Applied DESC) AS Position
                FROM {journal})
            DELETE FROM Versions WHERE Position > 1
            """);
    }

    private static string DropKeyword(string type) => type switch
    {
        "TR" => "TRIGGER",
        "P" => "PROCEDURE",
        "V" => "VIEW",
        _ => "FUNCTION"
    };

    // Coloca o nome entre colchetes e duplica o "]", para o nome nunca virar código SQL.
    private static string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

    private static void Log(string message) => Console.WriteLine($"Programmable object sync: {message}");

    private static List<string> ReadScriptNames(SqlTransaction transaction, string journal)
    {
        var names = new List<string>();
        using var command = CreateCommand(transaction, $"SELECT DISTINCT ScriptName FROM {journal}", null);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            names.Add(reader.GetString(0));

        return names;
    }

    private static void Execute(SqlTransaction transaction, string sql, string? value = null)
    {
        using var command = CreateCommand(transaction, sql, value);
        command.ExecuteNonQuery();
    }

    // Retorna null quando a consulta não traz linha ou traz NULL. sys.objects.type é char(2), então "P " vira "P".
    private static string? ReadValue(SqlTransaction transaction, string sql, string value)
    {
        using var command = CreateCommand(transaction, sql, value);
        return command.ExecuteScalar() is { } result and not DBNull ? result.ToString()!.Trim() : null;
    }

    private static SqlCommand CreateCommand(SqlTransaction transaction, string sql, string? value)
    {
        var command = new SqlCommand(sql, transaction.Connection, transaction);
        if (value != null)
            command.Parameters.AddWithValue("@value", value);

        return command;
    }
}
