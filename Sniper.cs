using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NitroSniper;

public enum RedeemOutcome
{
    Success,
    AlreadyRedeemed,
    Invalid,
    Captcha,
    RateLimited,
    NotEligible,
    Error
}

public sealed record RedeemResult(
    RedeemOutcome Outcome,
    string Code,
    string Detail,
    TimeSpan Elapsed,
    string? Plan = null,
    double RetryAfter = 0);

/// <summary>A gift code found in a message, plus where it came from.</summary>
public sealed record Candidate(string Code, string Where);

public static class Codes
{
    // discord.gift/<code>, discordapp.com/gifts/<code>, promos.discord.gg/<code>
    private static readonly Regex Pattern = new(
        @"(?:discord\.gift|discordapp\.com/gifts|promos\.discord\.gg)/([A-Za-z0-9_-]{16,32})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static IEnumerable<string> Extract(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        foreach (Match match in Pattern.Matches(text))
        {
            string code = match.Groups[1].Value;
            if (code.Length is >= 16 and <= 32) yield return code;
        }
    }
}

/// <summary>
/// The Discord REST calls. One HttpClient, connection reuse on, no proxy games —
/// requests go out over the same route the account is logged in on.
/// </summary>
public sealed class DiscordApi : IDisposable
{
    private readonly HttpClient _http;
    private readonly Config _config;

    public DiscordApi(Config config)
    {
        _config = config;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 8,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            EnableMultipleHttp2Connections = true,
            UseCookies = false
        };

        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://discord.com/"),
            Timeout = TimeSpan.FromSeconds(20)
        };
        _http.DefaultRequestVersion = HttpVersion.Version20;
        _http.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Authorization", _config.Token.Trim());
        request.Headers.TryAddWithoutValidation("User-Agent", _config.UserAgent);
        request.Headers.TryAddWithoutValidation("X-Discord-Locale", _config.Locale);
        request.Headers.TryAddWithoutValidation("X-Discord-Timezone", _config.Timezone);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        request.Headers.TryAddWithoutValidation("Origin", "https://discord.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://discord.com/channels/@me");
        if (!string.IsNullOrWhiteSpace(_config.SuperProperties))
        {
            request.Headers.TryAddWithoutValidation("X-Super-Properties", _config.SuperProperties.Trim());
        }
        request.Headers.TryAddWithoutValidation("X-Discord-Client-Release-Channel", "stable");
        request.Headers.TryAddWithoutValidation("X-Debug-Options", "bugReporterEnabled");
        return request;
    }

    /// <summary>
    /// One authenticated GET against /users/@me. It proves the token, the route
    /// out, and the super-properties blob in one call, without waiting for a
    /// gift to be posted.
    /// </summary>
    public async Task<(bool Ok, int Status, string Name, string Id, string Detail)> WhoAmIAsync(
        CancellationToken cancel)
    {
        try
        {
            using var response = await _http.SendAsync(Request(HttpMethod.Get, "api/v9/users/@me"), cancel)
                .ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = body.Length > 200 ? body[..200] : body;
                return (false, (int)response.StatusCode, "", "", detail);
            }
            using var document = JsonDocument.Parse(body);
            string name = document.RootElement.TryGetProperty("username", out var user) ? user.GetString() ?? "" : "";
            string id = document.RootElement.TryGetProperty("id", out var idNode) ? idNode.GetString() ?? "" : "";
            return (true, (int)response.StatusCode, name, id, "");
        }
        catch (Exception error)
        {
            return (false, 0, "", "", error.Message);
        }
    }

    /// <summary>
    /// First open DM channel. A redeem that names a real channel the account
    /// can see is treated as an in-client action; one that names nothing looks
    /// like an API script and gets challenged more often.
    /// </summary>
    public async Task<string?> FirstDmChannelAsync(CancellationToken cancel)
    {
        try
        {
            using var response = await _http.SendAsync(
                Request(HttpMethod.Get, "api/v9/users/@me/channels"), cancel).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            string body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var channel in document.RootElement.EnumerateArray())
            {
                if (!channel.TryGetProperty("id", out var id)) continue;
                // type 1 is a DM; type 3 is a group DM. Either is fine.
                if (channel.TryGetProperty("type", out var kind) &&
                    kind.ValueKind == JsonValueKind.Number &&
                    kind.GetInt32() is not (1 or 3)) continue;
                return id.GetString();
            }
        }
        catch (Exception)
        {
            // best effort - an empty channel id still redeems, just noisier
        }
        return null;
    }

    /// <summary>Cheap existence check. This endpoint does not ask for a captcha.</summary>
    public async Task<(RedeemOutcome Outcome, string Detail, double RetryAfter)> ValidateAsync(
        string code, CancellationToken cancel)
    {
        string path = $"api/v9/entitlements/gift-codes/{code}?with_application=false&with_subscription=false";
        try
        {
            using var response = await _http.SendAsync(Request(HttpMethod.Get, path), cancel)
                .ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);

            if (response.IsSuccessStatusCode) return (RedeemOutcome.Success, "exists", 0);
            if (response.StatusCode == HttpStatusCode.NotFound) return (RedeemOutcome.Invalid, "unknown code", 0);
            if ((int)response.StatusCode == 429)
            {
                double wait = ReadRetryAfter(body);
                return (RedeemOutcome.RateLimited, "rate limited on lookup", wait);
            }
            return (RedeemOutcome.Error, $"lookup {response.StatusCode} {Truncate(body)}", 0);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return (RedeemOutcome.Error, "lookup timed out", 0);
        }
        catch (HttpRequestException ex)
        {
            return (RedeemOutcome.Error, $"lookup failed: {ex.Message}", 0);
        }
    }

    public async Task<RedeemResult> RedeemAsync(string code, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();

        if (_config.ValidateBeforeRedeem)
        {
            var (outcome, detail, wait) = await ValidateAsync(code, cancel).ConfigureAwait(false);
            if (outcome == RedeemOutcome.Invalid)
            {
                return new RedeemResult(RedeemOutcome.Invalid, code, detail, clock.Elapsed);
            }
            if (outcome == RedeemOutcome.RateLimited)
            {
                return new RedeemResult(RedeemOutcome.RateLimited, code, detail, clock.Elapsed,
                    RetryAfter: wait);
            }
        }

        string path = $"api/v9/entitlements/gift-codes/{code}/redeem";
        string payload = JsonSerializer.Serialize(new
        {
            channel_id = string.IsNullOrWhiteSpace(_config.RedeemChannelId) ? null : _config.RedeemChannelId,
            with_application = false,
            with_subscription = false
        });

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var request = Request(HttpMethod.Post, path);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            try
            {
                using var response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    string? plan = ReadPlan(body);
                    return new RedeemResult(RedeemOutcome.Success, code, "redeemed", clock.Elapsed, plan);
                }

                if ((int)response.StatusCode == 429)
                {
                    double wait = ReadRetryAfter(body);
                    if (attempt < 3)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait, 0.4, 5)), cancel)
                            .ConfigureAwait(false);
                        continue;
                    }
                    return new RedeemResult(RedeemOutcome.RateLimited, code,
                        $"rate limited, retry after {wait:0.0}s", clock.Elapsed, RetryAfter: wait);
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return new RedeemResult(RedeemOutcome.Invalid, code, "unknown code", clock.Elapsed);
                }

                if (body.Contains("captcha", StringComparison.OrdinalIgnoreCase))
                {
                    return new RedeemResult(RedeemOutcome.Captcha, code,
                        "discord wants a captcha for this account", clock.Elapsed);
                }

                if (body.Contains("\"redeemed\"", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("already been redeemed", StringComparison.OrdinalIgnoreCase))
                {
                    return new RedeemResult(RedeemOutcome.AlreadyRedeemed, code,
                        "somebody got there first", clock.Elapsed);
                }

                if (body.Contains("cannot redeem", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("not eligible", StringComparison.OrdinalIgnoreCase))
                {
                    return new RedeemResult(RedeemOutcome.NotEligible, code,
                        "this account cannot take that gift", clock.Elapsed);
                }

                return new RedeemResult(RedeemOutcome.Error, code,
                    $"{(int)response.StatusCode} {Truncate(body)}", clock.Elapsed);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                if (attempt < 3) continue;
                return new RedeemResult(RedeemOutcome.Error, code, "timed out", clock.Elapsed);
            }
            catch (HttpRequestException ex)
            {
                if (attempt < 3) continue;
                return new RedeemResult(RedeemOutcome.Error, code, $"network: {ex.Message}", clock.Elapsed);
            }
        }

        return new RedeemResult(RedeemOutcome.Error, code, "gave up", clock.Elapsed);
    }

    private static double ReadRetryAfter(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("retry_after", out var value) &&
                value.TryGetDouble(out double seconds))
            {
                return seconds;
            }
        }
        catch (JsonException)
        {
            // fall through to the default
        }
        return 1.0;
    }

    private static string? ReadPlan(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("subscription_plan", out var plan) &&
                plan.TryGetProperty("name", out var name))
            {
                return name.GetString();
            }
        }
        catch (JsonException)
        {
            // a redeem that worked without a plan name is still a redeem that worked
        }
        return null;
    }

    private static string Truncate(string text) =>
        text.Length <= 180 ? text : text[..180] + "…";

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// Takes candidates off a queue and races them. Codes are deduplicated across
/// the whole session, because the same link gets reposted and re-embedded.
/// </summary>
public sealed class Sniper
{
    private readonly Config _config;
    private readonly DiscordApi _api;
    private readonly ConcurrentDictionary<string, byte> _seen = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Candidate> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop;
    private int _found;
    private int _won;

    public Sniper(Config config, CancellationTokenSource stop)
    {
        _config = config;
        _api = new DiscordApi(config);
        _stop = stop;
    }

    public int Found => _found;
    public int Won => _won;

    public void Offer(Candidate candidate)
    {
        if (!_seen.TryAdd(candidate.Code, 1)) return;
        Interlocked.Increment(ref _found);

        if (_config.LogAllCodes)
        {
            Log.Code($"{candidate.Code}  from {candidate.Where}");
        }

        _queue.Enqueue(candidate);
        _signal.Release();
    }

    public void Start()
    {
        int workers = Math.Clamp(_config.RedeemWorkers, 1, 4);
        for (int i = 0; i < workers; i++)
        {
            var thread = new Thread(Worker) { IsBackground = true, Name = $"sniper-{i}" };
            thread.Start();
        }
    }

    private void Worker()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                _signal.Wait(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_stop.IsCancellationRequested) break;
            if (!_queue.TryDequeue(out var candidate)) continue;

            try
            {
                RedeemResult result = _api.RedeemAsync(candidate.Code, _stop.Token)
                    .GetAwaiter().GetResult();
                Report(candidate, result);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Error($"{candidate.Code}  crashed: {ex.Message}");
            }
        }
    }

    private void Report(Candidate candidate, RedeemResult result)
    {
        string ms = $"{result.Elapsed.TotalMilliseconds:0}ms";

        switch (result.Outcome)
        {
            case RedeemOutcome.Success:
                Interlocked.Increment(ref _won);
                Log.Good($"REDEEMED  {candidate.Code}  {ms}  plan={result.Plan ?? "unknown"}  from {candidate.Where}");
                Log.Good($"          https://discord.gift/{candidate.Code}");
                break;

            case RedeemOutcome.AlreadyRedeemed:
                Log.Warn($"used      {candidate.Code}  {ms}  {result.Detail}");
                break;

            case RedeemOutcome.Captcha:
                Log.Error($"CAPTCHA   {candidate.Code}  {ms}  {result.Detail}");
                Log.Info("          matching superProperties and not spamming dead codes is what stops this.");
                if (_config.BrowserHandoffOnCaptcha) OpenRedeemPage(candidate.Code);
                break;

            case RedeemOutcome.RateLimited:
                Log.Warn($"limited   {candidate.Code}  {ms}  {result.Detail}");
                break;

            case RedeemOutcome.NotEligible:
                Log.Warn($"skipped   {candidate.Code}  {ms}  {result.Detail}");
                break;

            case RedeemOutcome.Invalid:
                if (_config.LogAllCodes) Log.Debug($"invalid   {candidate.Code}  {ms}");
                break;

            default:
                Log.Error($"error     {candidate.Code}  {ms}  {result.Detail}");
                break;
        }
    }

    private static void OpenRedeemPage(string code)
    {
        try
        {
            Process.Start(new ProcessStartInfo($"https://discord.com/gifts/{code}")
            {
                UseShellExecute = true
            });
            Log.Info("          opened the gift page - solve it there once and the run continues.");
        }
        catch (Exception ex)
        {
            Log.Debug($"could not open a browser: {ex.Message}");
        }
    }
}
