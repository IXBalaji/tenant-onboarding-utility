
using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MySqlConnector;

public static class ScriptRunner
{
    
    public static async Task ExecuteSqlScriptAsync(MySqlConnection connection, MySqlTransaction transaction, string sqlFilePath)
    {
        if (connection is null)
            throw new ArgumentNullException(nameof(connection), "Connection cannot be null.");

        if (connection.State != System.Data.ConnectionState.Open)
            throw new InvalidOperationException("Connection must be open before executing the SQL script.");

        if (!File.Exists(sqlFilePath))
            throw new FileNotFoundException($"SQL file not found: {sqlFilePath}");

      

        try
        {
            using var reader = new StreamReader(sqlFilePath, Encoding.UTF8);
            var sb = new StringBuilder();
            string? line;
            int commandCount = 0;

            while ((line = await reader.ReadLineAsync()) != null)
            {
                // Skip comments and blank lines
                if (line.StartsWith("--") || line.StartsWith("/*") || string.IsNullOrWhiteSpace(line))
                    continue;

                sb.AppendLine(line);

                // Execute when we reach a semicolon not inside quotes
                if (Regex.IsMatch(sb.ToString(), @"(?<=[^;]);(?=(?:[^']*'[^']*')*[^']*$)"))
                {
                    string sqlCommand = sb.ToString().Trim();
                    sqlCommand = CleanSql(sqlCommand);

                    if (!string.IsNullOrWhiteSpace(sqlCommand))
                    {
                        await using var cmd = new MySqlCommand(sqlCommand, connection, transaction);
                        await cmd.ExecuteNonQueryAsync();
                        commandCount++;
                    }

                    sb.Clear();
                }
            }

            // Handle any remaining command without a semicolon
            string remaining = sb.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(remaining))
            {
                remaining = CleanSql(remaining);
                await using var cmd = new MySqlCommand(remaining, connection, transaction);
                await cmd.ExecuteNonQueryAsync();
                commandCount++;
            }

            Console.WriteLine($"SQL script executed successfully! Executed {commandCount} statements.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error executing SQL script: {ex.Message}");
            throw;
        }
    }

    private static string CleanSql(string sql)
    {
        // Remove MySQL dump comments and version-specific metadata
        sql = Regex.Replace(sql, @"\/\*![0-9]{5}.*?\*\/;", "", RegexOptions.Singleline);
        sql = Regex.Replace(sql, @"--.*", "");      // line comments
        sql = Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline); // block comments
        return sql.Trim();
    }
}
