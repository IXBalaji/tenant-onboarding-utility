using MySqlConnector;


public static class Retry
{
    public static async Task Run(Func<Task> action, int attempts = 5, int initialDelayMs = 250)
    {
        int delay = initialDelayMs;
        for (int i = 1; ; i++)
        {
            try { await action(); return; }
            catch (MySqlException ex) when (IsTransient(ex) && i < attempts)
            { await Task.Delay(delay); delay = Math.Min(delay * 2, 8000); }
        }
    }


    public static async Task<T> Run<T>(Func<Task<T>> action, int attempts = 5, int initialDelayMs = 250)
    {
        T? result = default;
        await Run(async () => { result = await action(); });
        return result!;
    }


    private static bool IsTransient(MySqlException ex)
    {
        // Common transient conditions on RDS / networking
        return new[] { 1205, 1213, 1290, 1042, 1047, 2002, 2013 }.Contains(ex.Number);
    }
}