using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AutoSendCv.Infra.Db;

/// <summary>
/// Acesso ao arquivo SQLite. As operações são síncronas porque o SQLite é: as versões Async do
/// provedor bloqueiam do mesmo jeito.
/// </summary>
public class Database(string path)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public int Execute(string sql, params (string Name, object Value)[] args)
    {
        using var connection = Open();
        return Execute(connection, null, sql, args);
    }

    public static int Execute(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object Value)[] args)
    {
        using var command = Command(connection, tx, sql, args);
        return command.ExecuteNonQuery();
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object Value)[] args)
    {
        using var connection = Open();
        using var command = Command(connection, null, sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx, string sql, (string Name, object Value)[] args)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        return command;
    }

    /// <summary>Formato que a versão em Go também lê, para os dois poderem usar o mesmo arquivo.</summary>
    public static string FormatTime(DateTimeOffset time) =>
        time.ToString("yyyy-MM-dd HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture);

    /// <summary>
    /// Lê as datas desta versão e as gravadas pela versão em Go, que usam o time.String():
    /// "2026-10-16 21:06:12.231457149 -0300 -03 m=+42799.29".
    /// </summary>
    public static DateTimeOffset ParseTime(string text)
    {
        var parts = text.Split(' ');
        if (parts.Length >= 3)
        {
            var clock = parts[1].Length > 16 ? parts[1][..16] : parts[1]; // .NET vai até 7 casas; o Go grava 9
            var offset = parts[2].Insert(3, ":");
            text = $"{parts[0]} {clock} {offset}";
        }
        return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }
}
