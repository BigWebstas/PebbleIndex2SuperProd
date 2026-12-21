namespace Index2SP;

/// <summary>Delivers a timer message out loud (Home Assistant yell script) and to Telegram.
/// Best-effort and independent: one being down or switched off never silences the other.</summary>
public static class TimerAnnouncer
{
    public static Task AnnounceAsync(AppConfig config, Logger log, string message) =>
        Task.WhenAll(SpeakAsync(config, log, message), SendAsync(config, log, message));

    private static async Task SpeakAsync(AppConfig config, Logger log, string message)
    {
        if (!config.HomeAssistant.CanYell) return;
        try
        {
            using var ha = new HomeAssistantClient(config.HomeAssistant);
            if (!await ha.SpeakAsync(message))
                log.Info($"Timer not spoken: {config.HomeAssistant.YellDisabledBy} is on");
        }
        catch (Exception ex)
        {
            log.Warn($"Could not speak timer message: {ex.Message}");
        }
    }

    private static async Task SendAsync(AppConfig config, Logger log, string message)
    {
        var chatId = string.IsNullOrWhiteSpace(config.Timers.ChatId) ? config.WebhookReceipt.ChatId : config.Timers.ChatId;
        if (!config.Telegram.Enabled || string.IsNullOrWhiteSpace(config.Telegram.BotToken) || string.IsNullOrWhiteSpace(chatId)) return;
        try
        {
            using var telegram = new TelegramClient(config.Telegram);
            await telegram.SendMessageWithRetriesAsync(chatId, $"⏲ {message}", TelegramClient.BackgroundRetries, log);
        }
        catch (Exception ex)
        {
            log.Warn($"Could not send timer message to Telegram, gave up: {ex.Message}");
        }
    }
}
