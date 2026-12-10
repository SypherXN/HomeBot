using Discord;
using Discord.WebSocket;

/// <summary>
/// Shared readiness check for loops that start before the gateway is Ready. Sending into a
/// dead socket either drops the notification (Discord) or silently no-ops (notifier), so
/// callers skip the tick until the connection is up instead of marking work as delivered.
/// </summary>
internal static class DiscordGatewayGate
{
    internal static bool IsConnected(ConnectionState? state) => state == ConnectionState.Connected;

    internal static bool IsConnected(DiscordSocketHolder holder) => IsConnected(holder.Client?.ConnectionState);
}
