using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace TrackWashingMachine.Services;

/// <summary>
/// Thin wrapper over the Telegram Bot HTTP API. Never throws for transport or API
/// failures — a dead notification channel must not take the laundry system with it.
/// </summary>
public sealed class TelegramClient
{
    private readonly HttpClient _http;
    private readonly TelegramOptions _opts;
    private readonly ILogger<TelegramClient> _log;

    public TelegramClient(HttpClient http, IOptions<TelegramOptions> opts, ILogger<TelegramClient> log)
    {
        _http = http;
        _opts = opts.Value;
        _log  = log;
        // Must exceed PollTimeoutSeconds or every long-poll would abort client-side.
        _http.Timeout = TimeSpan.FromSeconds(_opts.PollTimeoutSeconds + 20);
    }

    public bool IsConfigured => _opts.IsConfigured;

    private string Base => $"https://api.telegram.org/bot{_opts.BotToken}";

    /// <summary>
    /// Telegram rejects an explicit "reply_markup": null with
    /// 400 "object expected as reply markup" — the field must be omitted entirely.
    /// Same for any other optional field we leave unset.
    /// </summary>
    private static readonly JsonSerializerOptions ApiJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Escapes text for parse_mode=HTML. Always apply to DB-sourced values.</summary>
    public static string Esc(string? s) => (s ?? "")
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    public Task<bool> SendToAdminAsync(string html, CancellationToken ct = default)
        => SendMessageAsync(_opts.AdminChatId, html, ct);

    public Task<bool> SendToAdminAsync(string html, object? replyMarkup, CancellationToken ct = default)
        => SendMessageAsync(_opts.AdminChatId, html, ct, replyMarkup);

    public async Task<bool> SendMessageAsync(
        string chatId, string html, CancellationToken ct = default, object? replyMarkup = null)
    {
        if (!_opts.IsConfigured) return false;
        try
        {
            using var resp = await _http.PostAsJsonAsync($"{Base}/sendMessage", new
            {
                chat_id = chatId,
                text = html,
                parse_mode = "HTML",
                disable_web_page_preview = true,
                reply_markup = replyMarkup
            }, ApiJson, ct);

            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                _log.LogWarning("Telegram sendMessage failed ({Code}): {Body}", (int)resp.StatusCode, body);
                return false;
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Telegram sendMessage error");
            return false;
        }
    }

    /// <summary>Uploads a file (the cycle's power-sample CSV) with an optional caption.</summary>
    public async Task<bool> SendDocumentAsync(
        string chatId, byte[] content, string fileName, string? captionHtml, CancellationToken ct = default)
    {
        if (!_opts.IsConfigured) return false;
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId), "chat_id");
            if (captionHtml is not null)
            {
                form.Add(new StringContent(captionHtml), "caption");
                form.Add(new StringContent("HTML"), "parse_mode");
            }
            var file = new ByteArrayContent(content);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/csv");
            form.Add(file, "document", fileName);

            using var resp = await _http.PostAsync($"{Base}/sendDocument", form, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                _log.LogWarning("Telegram sendDocument failed ({Code}): {Body}", (int)resp.StatusCode, body);
                return false;
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Telegram sendDocument error");
            return false;
        }
    }

    /// <summary>Rewrites an existing message, used to swap action buttons for the outcome.</summary>
    public async Task<bool> EditMessageTextAsync(
        string chatId, long messageId, string html, object? replyMarkup, CancellationToken ct = default)
    {
        if (!_opts.IsConfigured) return false;
        try
        {
            // Omitting reply_markup here is also how the inline keyboard gets removed
            // once a report is resolved.
            using var resp = await _http.PostAsJsonAsync($"{Base}/editMessageText", new
            {
                chat_id = chatId,
                message_id = messageId,
                text = html,
                parse_mode = "HTML",
                disable_web_page_preview = true,
                reply_markup = replyMarkup
            }, ApiJson, ct);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _log.LogWarning(ex, "Telegram editMessageText error"); return false; }
    }

    /// <summary>Clears the button's loading spinner; optionally shows a toast.</summary>
    public async Task AnswerCallbackAsync(string callbackId, string? text, CancellationToken ct = default)
    {
        if (!_opts.IsConfigured) return;
        try
        {
            using var _ = await _http.PostAsJsonAsync($"{Base}/answerCallbackQuery",
                new { callback_query_id = callbackId, text }, ApiJson, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _log.LogWarning(ex, "Telegram answerCallbackQuery error"); }
    }

    /// <summary>Builds an inline keyboard from rows of (label, callback_data) pairs.</summary>
    public static object Keyboard(params (string Text, string Data)[][] rows) => new
    {
        inline_keyboard = rows
            .Select(row => row.Select(b => new { text = b.Text, callback_data = b.Data }).ToArray())
            .ToArray()
    };

    /// <summary>
    /// Long-polls for updates. Returns an empty list on timeout or error so the caller
    /// can simply loop. <paramref name="offset"/> acknowledges everything before it.
    /// </summary>
    public async Task<List<TelegramUpdate>> GetUpdatesAsync(long offset, CancellationToken ct)
    {
        if (!_opts.IsConfigured) return [];
        try
        {
            var url = $"{Base}/getUpdates?offset={offset}&timeout={_opts.PollTimeoutSeconds}" +
                      "&allowed_updates=%5B%22message%22%2C%22callback_query%22%5D";
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogWarning("Telegram getUpdates failed ({Code})", (int)resp.StatusCode);
                return [];
            }
            var payload = await resp.Content.ReadFromJsonAsync<TelegramResponse<List<TelegramUpdate>>>(ct);
            return payload?.Result ?? [];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TaskCanceledException) { return []; }   // HttpClient timeout on a quiet poll
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Telegram getUpdates error");
            return [];
        }
    }

    /// <summary>Verifies the token. Returns the bot's @username, or null if the call fails.</summary>
    public async Task<string?> GetMeAsync(CancellationToken ct = default)
    {
        if (!_opts.IsConfigured) return null;
        try
        {
            var resp = await _http.GetFromJsonAsync<TelegramResponse<TelegramUser>>($"{Base}/getMe", ct);
            return resp?.Result?.Username;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Telegram getMe failed — check BotToken");
            return null;
        }
    }
}

public sealed class TelegramResponse<T>
{
    [JsonPropertyName("ok")]     public bool Ok { get; set; }
    [JsonPropertyName("result")] public T? Result { get; set; }
}

public sealed class TelegramUpdate
{
    [JsonPropertyName("update_id")]      public long UpdateId { get; set; }
    [JsonPropertyName("message")]        public TelegramMessage? Message { get; set; }
    [JsonPropertyName("callback_query")] public TelegramCallbackQuery? CallbackQuery { get; set; }
}

public sealed class TelegramMessage
{
    [JsonPropertyName("message_id")] public long MessageId { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("chat")] public TelegramChat? Chat { get; set; }
    [JsonPropertyName("from")] public TelegramUser? From { get; set; }
}

public sealed class TelegramCallbackQuery
{
    [JsonPropertyName("id")]      public string Id { get; set; } = "";
    [JsonPropertyName("data")]    public string? Data { get; set; }
    [JsonPropertyName("message")] public TelegramMessage? Message { get; set; }
    [JsonPropertyName("from")]    public TelegramUser? From { get; set; }
}

public sealed class TelegramChat
{
    [JsonPropertyName("id")] public long Id { get; set; }
}

public sealed class TelegramUser
{
    [JsonPropertyName("id")]       public long Id { get; set; }
    [JsonPropertyName("username")] public string? Username { get; set; }
}
