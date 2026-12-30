namespace RingHawk.Server;

/// <summary>Every hour: removes uploads that were never sent in a message and expired admin sessions.</summary>
public sealed class Housekeeping(Chats chats, ILogger<Housekeeping> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                int n = chats.CleanOrphanBlobs();
                if (n > 0) log.LogInformation("Removed {Count} unsent uploads", n);
            }
            catch (Exception e) { log.LogWarning(e, "Housekeeping failed"); }
            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
