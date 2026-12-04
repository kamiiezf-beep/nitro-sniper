using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace NitroSniper;

/// <summary>
/// Discord gateway over a raw ClientWebSocket.
///
/// This is the part that makes the EXE faster than a browser tab: the socket is
/// already open and identified before a code is ever posted, so the work on
/// arrival is one regex over one string and one HTTPS request. A client that
/// renders the message first has already lost.
/// </summary>
public sealed class Gateway : IAsyncDisposable
{
    private const string GatewayUrl = "wss://gateway.discord.gg/?v=10&encoding=json";

    private readonly Config _config;
    private readonly Sniper _sniper;
    private readonly CancellationTokenSource _stop;

    private ClientWebSocket? _socket;
    private string? _sessionId;
    private string? _resumeUrl;
    private int _sequence = -1;
    private int _heartbeatMs = 41250;
    private long _heartbeatSentAt;
    private bool _acked = true;

    public Gateway(Config config, Sniper sniper, CancellationTokenSource stop)
    {
        _config = config;
        _sniper = sniper;
        _stop = stop;
    }

    public async Task RunAsync()
    {
        int attempt = 0;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await ConnectAndReadAsync().ConfigureAwait(false);
                attempt = 0;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                attempt++;
                int wait = Math.Min(60, 2 * attempt);
                Log.Warn($"gateway dropped ({ex.Message}) - reconnecting in {wait}s");
                await Task.Delay(TimeSpan.FromSeconds(wait), _stop.Token).ConfigureAwait(false);
            }
        }
    }

    private async Task ConnectAndReadAsync()
    {
        _socket = new ClientWebSocket();
        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        _socket.Options.SetRequestHeader("User-Agent", _config.UserAgent);
        _socket.Options.SetRequestHeader("Origin", "https://discord.com");

        string url = _resumeUrl ?? GatewayUrl;
        Log.Info($"connecting to gateway ({( _resumeUrl is null ? "fresh" : "resume" )})");
        await _socket.ConnectAsync(new Uri(url), _stop.Token).ConfigureAwait(false);

        var heartbeat = HeartbeatLoopAsync(_stop.Token);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        using var frame = new MemoryStream(256 * 1024);

        try
        {
            while (_socket.State == WebSocketState.Open && !_stop.IsCancellationRequested)
            {
                frame.SetLength(0);

                WebSocketReceiveResult part;
                do
                {
                    part = await _socket.ReceiveAsync(buffer, _stop.Token).ConfigureAwait(false);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        WebSocketCloseStatus? status = _socket.CloseStatus;
                        string reason = _socket.CloseStatusDescription ?? "";
                        int closeCode = status is null ? 0 : (int)status.Value;

                        if (IsFatalClose(closeCode))
                        {
                            Log.Error($"gateway refused the session: {closeCode} {reason}".TrimEnd());
                            _stop.Cancel();
                            return;
                        }

                        Log.Warn($"gateway closed the socket ({closeCode} {reason})".TrimEnd());
                        return;
                    }
                    frame.Write(buffer, 0, part.Count);
                }
                while (!part.EndOfMessage);

                Handle(frame.GetBuffer().AsMemory(0, (int)frame.Length), part.MessageType);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            await heartbeat.ConfigureAwait(false);
        }
    }

    private void Handle(ReadOnlyMemory<byte> payload, WebSocketMessageType type)
    {
        if (type != WebSocketMessageType.Text) return;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (JsonException ex)
        {
            Log.Debug($"unreadable gateway frame: {ex.Message}");
            return;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("s", out var seq) && seq.ValueKind == JsonValueKind.Number)
            {
                _sequence = seq.GetInt32();
            }

            if (!root.TryGetProperty("op", out var op) || !op.TryGetInt32(out int code)) return;
            root.TryGetProperty("d", out var data);

            switch (code)
            {
                case 10: // HELLO
                    if (data.ValueKind == JsonValueKind.Object &&
                        data.TryGetProperty("heartbeat_interval", out var interval) &&
                        interval.TryGetInt32(out int ms))
                    {
                        _heartbeatMs = ms;
                    }
                    // A HELLO on an existing session means this is a reconnect.
                    // Sending IDENTIFY there costs the session and, on a busy
                    // account, an identify rate limit - RESUME keeps both.
                    if (_sessionId is not null && _sequence >= 0)
                    {
                        Resume();
                    }
                    else
                    {
                        Identify();
                    }
                    break;

                case 11: // HEARTBEAT_ACK
                    _acked = true;
                    break;

                case 7: // RECONNECT
                    _resumeUrl = GatewayUrl;
                    _socket?.Abort();
                    break;

                case 9: // INVALID_SESSION
                    // d==true means the session can be resumed; d==false means
                    // the gateway threw it away and only a fresh IDENTIFY works.
                    bool resumable = data.ValueKind == JsonValueKind.True;
                    if (!resumable)
                    {
                        _sessionId = null;
                        _resumeUrl = null;
                        _sequence = -1;
                    }
                    _socket?.Abort();
                    break;

                case 0: // DISPATCH
                    Dispatch(root, data);
                    break;
            }
        }
    }

    private void Dispatch(JsonElement root, JsonElement data)
    {
        string? type = root.TryGetProperty("t", out var t) ? t.GetString() : null;
        if (type is null) return;

        switch (type)
        {
            case "READY":
                _sessionId = data.TryGetProperty("session_id", out var sid) ? sid.GetString() : null;
                _resumeUrl = data.TryGetProperty("resume_gateway_url", out var rgu)
                    ? rgu.GetString() + "/?v=10&encoding=json"
                    : null;
                string name = "unknown";
                if (data.TryGetProperty("user", out var user) &&
                    user.TryGetProperty("username", out var uname))
                {
                    name = uname.GetString() ?? "unknown";
                    if (user.TryGetProperty("discriminator", out var disc) &&
                        disc.GetString() is { Length: > 1 } d && d != "0")
                    {
                        name += "#" + d;
                    }
                }
                Log.Good($"connected as {name} (session {( _sessionId ?? "?" ).Split('.')[0]})");
                break;

            case "RESUMED":
                Log.Good("session resumed - nothing was missed");
                break;

            case "MESSAGE_CREATE":
                OnMessage(data);
                break;

            case "MESSAGE_UPDATE":
                // edits are a common way to slip a code past filters
                OnMessage(data);
                break;
        }
    }

    private void OnMessage(JsonElement message)
    {
        string channelId = message.TryGetProperty("channel_id", out var cid) ? cid.GetString() ?? "" : "";
        string guildId = message.TryGetProperty("guild_id", out var gid) ? gid.GetString() ?? "" : "";

        if (_config.Guilds.Count > 0 && !_config.Guilds.Contains(guildId)) return;
        if (_config.IgnoredGuilds.Contains(guildId)) return;

        string where = guildId.Length > 0 ? $"guild {guildId}" : "DM";
        string author = "someone";
        if (message.TryGetProperty("author", out var authorNode) &&
            authorNode.TryGetProperty("username", out var uname))
        {
            author = uname.GetString() ?? "someone";
        }

        // content first - fastest path
        if (message.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.String)
        {
            foreach (string code in Codes.Extract(content.GetString()))
            {
                _sniper.Offer(new Candidate(code, $"{where} / {author}"));
            }
        }

        // links also arrive inside embeds, which have their own text fields
        if (message.TryGetProperty("embeds", out var embeds) && embeds.ValueKind == JsonValueKind.Array)
        {
            foreach (var embed in embeds.EnumerateArray())
            {
                foreach (string field in new[] { "url", "title", "description" })
                {
                    if (!embed.TryGetProperty(field, out var value) ||
                        value.ValueKind != JsonValueKind.String) continue;
                    foreach (string code in Codes.Extract(value.GetString()))
                    {
                        _sniper.Offer(new Candidate(code, $"{where} / {author} (embed)"));
                    }
                }
            }
        }

        _ = channelId;
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_heartbeatMs, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_socket is null || _socket.State != WebSocketState.Open) continue;

            if (!_acked && _heartbeatSentAt > 0 &&
                Environment.TickCount64 - _heartbeatSentAt > _heartbeatMs * 2)
            {
                Log.Warn("gateway stopped acknowledging heartbeats - reconnecting");
                _socket.Abort();
                return;
            }

            byte[] frame = Encoding.UTF8.GetBytes(
                $"{{\"op\":1,\"d\":{(_sequence >= 0 ? _sequence.ToString() : "null")}}}");
            try
            {
                await _socket.SendAsync(frame, WebSocketMessageType.Text, true, cancel)
                    .ConfigureAwait(false);
                _acked = false;
                _heartbeatSentAt = Environment.TickCount64;
            }
            catch (Exception)
            {
                return;
            }
        }
    }

    private void Identify()
    {
        object properties = new
        {
            os = "Windows",
            browser = "Chrome",
            device = "",
            system_locale = _config.Locale,
            browser_user_agent = _config.UserAgent,
            browser_version = "128.0.0.0",
            os_version = "10",
            referrer = "",
            referring_domain = "",
            release_channel = "stable",
            client_build_number = 350000
        };

        var identify = new
        {
            op = 2,
            d = new
            {
                token = _config.Token.Trim(),
                capabilities = 16381,
                properties,
                presence = new { status = "online", since = 0, activities = Array.Empty<object>(), afk = false },
                compress = false
            }
        };

        Send(JsonSerializer.Serialize(identify));
        Log.Info("identify sent");
    }

    /// <summary>
    /// Opcode 6. Carries the session id and the last sequence seen, so the
    /// gateway replays everything that arrived while the socket was down.
    /// </summary>
    private void Resume()
    {
        var resume = new
        {
            op = 6,
            d = new
            {
                token = _config.Token.Trim(),
                session_id = _sessionId,
                seq = _sequence
            }
        };

        Send(JsonSerializer.Serialize(resume));
        Log.Info($"resume sent from seq {_sequence}");
    }

    private static bool IsFatalClose(int code) => code is 4004 or 4010 or 4011 or 4012 or 4013 or 4014;

    private void Send(string json)
    {
        if (_socket is null || _socket.State != WebSocketState.Open) return;
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        _socket.SendAsync(bytes, WebSocketMessageType.Text, true, _stop.Token)
            .GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (_socket is null) return;
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // closing a dead socket is not an error worth reporting
        }
        _socket.Dispose();
    }
}
