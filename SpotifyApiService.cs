using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DynamicIsland;

// Управление громкостью внутри самого Spotify через Spotify Web API (нужен Premium).
// Вход — OAuth с PKCE (секрет не нужен): один раз открывается браузер, дальше хватает refresh-токена.
public class SpotifyApiService
{
    // Этот адрес нужно добавить в Redirect URIs приложения на developer.spotify.com
    public const string RedirectUri = "http://127.0.0.1:54321/callback";
    private const string Scopes = "user-read-playback-state user-modify-playback-state";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    private readonly AppSettings _settings;
    private string? _accessToken;
    private DateTime _accessExpires = DateTime.MinValue;

    // Для сглаживания перетаскивания ползунка: шлём не чаще раза в ~150 мс
    private int _pendingVolume = -1;
    private bool _sending;

    public SpotifyApiService(AppSettings settings) => _settings = settings;

    public bool IsConnected =>
        !string.IsNullOrEmpty(_settings.SpotifyClientId) && !string.IsNullOrEmpty(_settings.SpotifyRefreshToken);

    public void Disconnect()
    {
        _settings.SpotifyRefreshToken = "";
        _accessToken = null;
        SettingsService.Save(_settings);
    }

    // ---------- Вход ----------

    // Открывает браузер и ждёт ответа. Возвращает null при успехе, иначе текст ошибки
    public async Task<string?> ConnectAsync()
    {
        string clientId = _settings.SpotifyClientId;
        if (string.IsNullOrWhiteSpace(clientId)) return "Не указан Client ID";

        string verifier = RandomUrlString(64);
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string state = RandomUrlString(16);

        using var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:54321/");
        try { listener.Start(); }
        catch { return "Не удалось открыть порт 54321 для ответа от Spotify"; }

        string url = "https://accounts.spotify.com/authorize" +
            "?client_id=" + Uri.EscapeDataString(clientId) +
            "&response_type=code" +
            "&redirect_uri=" + Uri.EscapeDataString(RedirectUri) +
            "&scope=" + Uri.EscapeDataString(Scopes) +
            "&code_challenge_method=S256" +
            "&code_challenge=" + challenge +
            "&state=" + state;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { return "Не удалось открыть браузер"; }

        string? code = null;
        string? error = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var ctxTask = listener.GetContextAsync();
            if (await Task.WhenAny(ctxTask, Task.Delay(Timeout.Infinite, cts.Token)) != ctxTask)
                return "Время ожидания входа истекло";

            var ctx = await ctxTask;
            var query = ctx.Request.QueryString;
            if (query["state"] != state) error = "Неверный ответ Spotify";
            else if (query["error"] != null) error = "Вход отменён";
            else code = query["code"];

            string html = "<html><head><meta charset='utf-8'></head><body style='font-family:Segoe UI;" +
                "background:#111;color:#fff;text-align:center;padding-top:80px'><h2>" +
                (code != null ? "Готово! Можно закрыть вкладку." : "Не получилось.") + "</h2></body></html>";
            byte[] bytes = Encoding.UTF8.GetBytes(html);
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
        catch (Exception ex) { return ex.Message; }

        if (code == null) return error ?? "Вход не удался";

        var result = await RequestTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = clientId,
            ["code_verifier"] = verifier
        });
        return result ? null : "Spotify не выдал токен (проверьте Client ID и Redirect URI)";
    }

    private async Task<bool> RequestTokenAsync(Dictionary<string, string> form)
    {
        try
        {
            using var resp = await Http.PostAsync("https://accounts.spotify.com/api/token", new FormUrlEncodedContent(form));
            if (!resp.IsSuccessStatusCode)
            {
                // Токен отозван — просим войти заново
                if (form["grant_type"] == "refresh_token" && resp.StatusCode == HttpStatusCode.BadRequest)
                    Disconnect();
                return false;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            _accessToken = root.GetProperty("access_token").GetString();
            _accessExpires = DateTime.UtcNow.AddSeconds(root.GetProperty("expires_in").GetInt32() - 60);
            if (root.TryGetProperty("refresh_token", out var rt) && rt.GetString() is { Length: > 0 } newRefresh)
            {
                _settings.SpotifyRefreshToken = newRefresh;
                SettingsService.Save(_settings);
            }
            return _accessToken != null;
        }
        catch { return false; }
    }

    private async Task<string?> GetTokenAsync()
    {
        if (!IsConnected) return null;
        if (_accessToken != null && DateTime.UtcNow < _accessExpires) return _accessToken;

        bool ok = await RequestTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = _settings.SpotifyRefreshToken,
            ["client_id"] = _settings.SpotifyClientId
        });
        return ok ? _accessToken : null;
    }

    // ---------- Громкость ----------

    // Громкость 0..1 активного устройства Spotify; null — нет активного устройства или нет связи
    public async Task<float?> GetVolumeAsync()
    {
        string? token = await GetTokenAsync();
        if (token == null) return null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await Http.SendAsync(req);
            if (resp.StatusCode != HttpStatusCode.OK) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("device", out var device) ||
                device.ValueKind != JsonValueKind.Object) return null;
            if (device.TryGetProperty("volume_percent", out var vp) && vp.ValueKind == JsonValueKind.Number)
                return vp.GetInt32() / 100f;
            return null;
        }
        catch { return null; }
    }

    // Ставит громкость; не чаще раза в ~150 мс (при перетаскивании уходит только последнее значение).
    // Возвращает false, если Spotify не принял — тогда вызывающий может использовать микшер Windows
    public async Task<bool> SetVolumeAsync(float volume)
    {
        _pendingVolume = (int)Math.Round(Math.Clamp(volume, 0f, 1f) * 100);
        if (_sending) return true;

        _sending = true;
        bool ok = true;
        try
        {
            while (_pendingVolume >= 0)
            {
                int value = _pendingVolume;
                _pendingVolume = -1;
                ok = await SendVolumeAsync(value);
                if (!ok) { _pendingVolume = -1; break; }
                await Task.Delay(150);
            }
        }
        finally { _sending = false; }
        return ok;
    }

    private async Task<bool> SendVolumeAsync(int percent)
    {
        string? token = await GetTokenAsync();
        if (token == null) return false;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Put,
                "https://api.spotify.com/v1/me/player/volume?volume_percent=" + percent);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new ByteArrayContent(Array.Empty<byte>());
            using var resp = await Http.SendAsync(req);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    // ---------- Вспомогательное ----------

    private static string RandomUrlString(int length) =>
        Base64Url(RandomNumberGenerator.GetBytes(length)).Substring(0, length);

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
