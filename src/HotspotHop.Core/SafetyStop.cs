namespace HotspotHop.Core;

public static class SafetyStop
{
    // Never restore ordinary TTL while disconnect is unconfirmed or has failed.
    public static async Task ExecuteAsync(Func<Task> disconnect, Func<Task> restore)
    {
        await disconnect();
        await restore();
    }
}
