internal static class SmokeTime
{
    public static TimeSpan Start => Deadline("COMMLAB_SMOKE_START_SECONDS", 20);
    public static TimeSpan Close => Deadline("COMMLAB_SMOKE_CLOSE_SECONDS", 10);

    private static TimeSpan Deadline(string variable, int seconds)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        return value is null ? TimeSpan.FromSeconds(seconds)
            : int.TryParse(value, out var n) && n > 0 && n <= int.MaxValue / 1000
                ? TimeSpan.FromSeconds(n) : throw new ArgumentException($"Invalid {variable}");
    }
}
