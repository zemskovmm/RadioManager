using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace RadioManager.Backend;

public static class SchemaMigrator
{
    // MySQL DDL commits implicitly: each migration statement is restart-safe; mark the version only after all succeed.
    public static async Task ApplyAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var lockName = "radiomanager-schema-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connection.Database)))[..32];
        await using var acquire = new MySqlCommand("SELECT GET_LOCK(@name, 60)", connection);
        acquire.Parameters.AddWithValue("name", lockName);
        if (Convert.ToInt32(await acquire.ExecuteScalarAsync(cancellationToken)) != 1) throw new InvalidOperationException("Schema migration lock unavailable.");
        try
        {
            await using var bootstrap = new MySqlCommand("CREATE TABLE IF NOT EXISTS SchemaVersions (Version INT PRIMARY KEY, Sha256 CHAR(64) NOT NULL) ENGINE=InnoDB", connection);
            await bootstrap.ExecuteNonQueryAsync(cancellationToken);
            var assembly = typeof(SchemaMigrator).Assembly;
            foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order())
            {
                var version = int.Parse(resource.Split('.')[^2].Split('_')[0], System.Globalization.CultureInfo.InvariantCulture);
                using var stream = assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                var sql = await reader.ReadToEndAsync(cancellationToken);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
                await using var existing = new MySqlCommand("SELECT Sha256 FROM SchemaVersions WHERE Version=@version", connection);
                existing.Parameters.AddWithValue("version", version);
                var previous = await existing.ExecuteScalarAsync(cancellationToken);
                if (previous is string value)
                {
                    if (value != hash) throw new InvalidOperationException("Applied migration has changed.");
                    continue;
                }
                foreach (var statement in sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    await using var command = new MySqlCommand(statement, connection);
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                await using var record = new MySqlCommand("INSERT INTO SchemaVersions VALUES (@version,@hash)", connection);
                record.Parameters.AddWithValue("version", version); record.Parameters.AddWithValue("hash", hash);
                await record.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        finally
        {
            await using var release = new MySqlCommand("SELECT RELEASE_LOCK(@name)", connection);
            release.Parameters.AddWithValue("name", lockName);
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }
}
