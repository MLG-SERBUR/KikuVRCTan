using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Serilog;

namespace KikitanTranslator.Base.Translators;

public sealed class CloudflareTranslator : ITranslator
{
    private const string Model = "@cf/meta/m2m100-1.2b";
    private const string ApiBase = "https://api.cloudflare.com/client/v4/accounts/";

    private readonly string _accountId;
    private readonly string _apiToken;
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(5) };

    public CloudflareTranslator(string accountId, string apiToken)
    {
        _accountId = accountId.Trim();
        _apiToken = apiToken.Trim();
    }

    public string? Translate(string text, string source, string target)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var timer = Stopwatch.StartNew();
        var url = $"{ApiBase}{Uri.EscapeDataString(_accountId)}/ai/run/{Model}";
        var body = JsonSerializer.Serialize(new
        {
            text,
            source_lang = LanguageCode(source),
            target_lang = LanguageCode(target),
        });

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiToken);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            using var response = _httpClient.SendAsync(request).GetAwaiter().GetResult();
            var responseText = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            Log.Debug("[CLOUDFLARE] Translation response: status={Status}, elapsedMs={ElapsedMs}, source={Source}, target={Target}, chars={Chars}",
                (int)response.StatusCode, timer.ElapsedMilliseconds, source, target, text.Length);

            if (!response.IsSuccessStatusCode)
            {
                Log.Warning("[CLOUDFLARE] Translation API returned status {Status}", (int)response.StatusCode);
                return null;
            }

            using var document = JsonDocument.Parse(responseText);
            var root = document.RootElement;
            if (!root.TryGetProperty("success", out var success) || !success.GetBoolean())
            {
                Log.Warning("[CLOUDFLARE] Translation API reported failure");
                return null;
            }

            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
            {
                Log.Warning("[CLOUDFLARE] Translation response did not contain a result object");
                return null;
            }

            var hasTranslation = result.TryGetProperty("translated_text", out var translatedText) ||
                                 result.TryGetProperty("answer", out translatedText);
            if (!hasTranslation)
            {
                Log.Warning("[CLOUDFLARE] Translation response did not contain translated text");
                return null;
            }

            var translated = translatedText.GetString()?.Trim();
            return string.IsNullOrWhiteSpace(translated) ? null : translated;
        }
        catch (Exception e)
        {
            Log.Warning(e, "[CLOUDFLARE] Translation failed: elapsedMs={ElapsedMs}, source={Source}, target={Target}",
                timer.ElapsedMilliseconds, source, target);
            return null;
        }
    }

    private static string LanguageCode(string language)
    {
        var code = language.Trim().ToLowerInvariant();
        var separator = code.IndexOfAny(['-', '_']);
        return separator > 0 ? code[..separator] : code;
    }

    public void Dispose() => _httpClient.Dispose();
}
