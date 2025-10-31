using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using MySqlConnector;

public static class SchemaClone
{
    public static async Task CloneTableSchemasAsync(MySqlConnection serverConn, string sourceDb, string targetDb, string charset = "utf8mb4", string collation = "utf8mb4_0900_ai_ci")
    {
        if (serverConn is null) throw new ArgumentNullException(nameof(serverConn));

        await Exec(serverConn, $"CREATE DATABASE IF NOT EXISTS `{targetDb}` CHARACTER SET {charset} COLLATE {collation};");

        var tables = await List(serverConn,
            @"SELECT TABLE_NAME
              FROM INFORMATION_SCHEMA.TABLES
              WHERE TABLE_SCHEMA=@s AND TABLE_TYPE='BASE TABLE'
              ORDER BY TABLE_NAME;",
            P("@s", sourceDb));

        await Exec(serverConn, $"USE `{targetDb}`;");
        await Exec(serverConn, "SET FOREIGN_KEY_CHECKS=0;");

        foreach (var t in tables)
        {
            var ddl = await ShowCreate(serverConn, $"SHOW CREATE TABLE `{sourceDb}`.`{t}`;", 1);

            var exists = await Scalar<int>(serverConn,
                @"SELECT COUNT(*)
                  FROM INFORMATION_SCHEMA.TABLES
                  WHERE TABLE_SCHEMA=@db AND TABLE_NAME=@t;",
                P("@db", targetDb), P("@t", t));

            if (exists == 0)
            {
                await Exec(serverConn, ddl);
            }

            // Always reset counter for safety (ensures predictable next IDs)
            await Exec(serverConn, $"ALTER TABLE `{targetDb}`.`{t}` AUTO_INCREMENT = 1;");
        }

        await Exec(serverConn, "SET FOREIGN_KEY_CHECKS=1;");
        Console.WriteLine($"[SchemaClone] Schema clone complete from `{sourceDb}` → `{targetDb}`.");
    }

    public static async Task SeedMasterTablesAsync(MySqlConnection serverConn, string sourceDb, string targetDb, IEnumerable<string> masterTables)
    {
        if (serverConn is null) throw new ArgumentNullException(nameof(serverConn));
        if (string.IsNullOrWhiteSpace(sourceDb)) throw new ArgumentException("sourceDb is required", nameof(sourceDb));
        if (string.IsNullOrWhiteSpace(targetDb)) throw new ArgumentException("targetDb is required", nameof(targetDb));

        await Exec(serverConn, $"USE `{targetDb}`;");
        await Exec(serverConn, "SET FOREIGN_KEY_CHECKS=0;");

        try
        {
            foreach (var name in masterTables)
            {
                var t = (name ?? string.Empty).Trim('`', ' ', '\t', '\r', '\n');

                var srcOk = await Scalar<int>(serverConn,
                    @"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES
                      WHERE TABLE_SCHEMA=@s AND TABLE_NAME=@t;",
                    P("@s", sourceDb), P("@t", t));

                var tgtOk = await Scalar<int>(serverConn,
                    @"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES
                      WHERE TABLE_SCHEMA=@s AND TABLE_NAME=@t;",
                    P("@s", targetDb), P("@t", t));

                if (srcOk == 0 || tgtOk == 0)
                    throw new InvalidOperationException($"Master table '{t}' missing in source or target.");

                // Truncate for atomic reset (auto_increment resets automatically)
                await Exec(serverConn, $"TRUNCATE TABLE `{targetDb}`.`{t}`;");

                if (string.Equals(t, "listoptions", StringComparison.OrdinalIgnoreCase))
                {
                    await Exec(serverConn, $@"
                        INSERT INTO `{targetDb}`.`{t}`
                        SELECT * FROM `{sourceDb}`.`{t}`
                        WHERE `Type` NOT IN ('Machine Type','Machine Issue Type');");
                }
                else
                {
                    await Exec(serverConn, $@"
                        INSERT INTO `{targetDb}`.`{t}`
                        SELECT * FROM `{sourceDb}`.`{t}`;");
                }
            }
            
            Console.WriteLine("[SchemaClone] Master tables seeded successfully.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[SchemaClone]  Error seeding master tables: {ex.Message}");
            throw;
        }
        finally
        {
            await Exec(serverConn, "SET FOREIGN_KEY_CHECKS=1;");
        }
    }

    // ---------- helpers ----------
    private static async Task Exec(MySqlConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 120;
        await Retry.Run(() => cmd.ExecuteNonQueryAsync());
    }

    private static async Task<string> ShowCreate(MySqlConnection c, string sql, int ddlColIndex)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 120;

        return await Retry.Run(async () =>
        {
            using var r = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow);
            if (!await r.ReadAsync())
                throw new InvalidOperationException("SHOW CREATE returned no rows.");
            return r.GetString(ddlColIndex);
        });
    }

    private static async Task<List<string>> List(MySqlConnection c, string sql, params MySqlParameter[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps);

        var list = new List<string>();
        using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(r.GetString(0));
        return list;
    }

    private static async Task<T> Scalar<T>(MySqlConnection c, string sql, params MySqlParameter[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps);
        var o = await cmd.ExecuteScalarAsync();
        return (T)Convert.ChangeType(o, typeof(T));
    }

    private static MySqlParameter P(string name, object? value) => new(name, value ?? DBNull.Value);
}
