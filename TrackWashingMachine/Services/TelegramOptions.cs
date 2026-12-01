namespace TrackWashingMachine.Services;

/// <summary>
/// Telegram bot configuration, bound from the "Telegram" section of appsettings.json.
/// Notifications go to a single admin chat; tenants are not messaged.
/// </summary>
public sealed class TelegramOptions
{
    public const string SectionName = "Telegram";

    public bool Enabled { get; set; }

    /// <summary>Token from @BotFather, e.g. "123456:ABC-DEF...".</summary>
    public string BotToken { get; set; } = "";

    /// <summary>
    /// The only chat that receives notifications and may issue commands.
    /// Every other chat is ignored, so the bot cannot be driven by strangers.
    /// </summary>
    public string AdminChatId { get; set; } = "";

    // ── Which machine events to announce ──
    public bool NotifyCycleStarted { get; set; } = true;
    public bool NotifyCycleEnded   { get; set; } = true;
    /// <summary>User pressed Start but the machine is not drawing power yet. Off by default — chatty.</summary>
    public bool NotifyCycleClaimed { get; set; }
    /// <summary>Plug cut mid-cycle, stale-cycle force end, idle auto-shutoff.</summary>
    public bool NotifyAnomalies    { get; set; } = true;

    /// <summary>Send a short message when the app starts, so you know a deploy landed.</summary>
    public bool NotifyStartup { get; set; } = true;

    /// <summary>Seconds to hold each long-poll open. Telegram allows up to 50.</summary>
    public int PollTimeoutSeconds { get; set; } = 30;

    public bool IsConfigured =>
        Enabled && !string.IsNullOrWhiteSpace(BotToken) && !string.IsNullOrWhiteSpace(AdminChatId);
}
