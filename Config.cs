using System.Text.Json;
using System.Text.Json.Serialization;

namespace NitroSniper;

/// <summary>
/// Everything the sniper needs to run. Written to disk on first launch so it
/// can be edited with Notepad instead of guessed at in the command line.
/// </summary>
public sealed class Config
{
    /// <summary>User account token. Required.</summary>
    public string Token { get; set; } = "";

    /// <summary>
    /// Channel id sent with the redeem call. Discord uses it to decide where a
    /// redeemed gift is announced. Any channel the account can see works;
    /// leaving it empty is accepted but raises the odds of a captcha challenge.
    /// </summary>
    public string RedeemChannelId { get; set; } = "";

    /// <summary>
    /// The exact X-Super-Properties blob the web client sends for this account.
    /// A fingerprint that does not match the one Discord has seen on this
    /// account is one of the main reasons the redeem endpoint asks for a
    /// captcha, so paste the real one (see README).
    /// </summary>
    public string SuperProperties { get; set; } = "";

    public string Locale { get; set; } = "en-US";

    public string Timezone { get; set; } = "Europe/London";

    /// <summary>
    /// Check the code with GET before redeeming it. A GET has no captcha risk,
    /// and every dead code you do not POST is a captcha you never see. Turning
    /// this off makes each attempt roughly 40ms faster and much more likely to
    /// get the account challenged.
    /// </summary>
    public bool ValidateBeforeRedeem { get; set; } = true;

    /// <summary>How many workers race a single code. 1 is enough; 2 is the ceiling that helps.</summary>
    public int RedeemWorkers { get; set; } = 1;

    /// <summary>Only snipe codes seen in these guild ids. Empty means every guild plus DMs.</summary>
    public List<string> Guilds { get; set; } = new();

    /// <summary>Ignore codes from these guild ids.</summary>
    public List<string> IgnoredGuilds { get; set; } = new();

    /// <summary>Open the redeem page in the default browser when Discord demands a captcha.</summary>
    public bool BrowserHandoffOnCaptcha { get; set; } = true;

    /// <summary>Print every code found, not just the ones that redeem.</summary>
    public bool LogAllCodes { get; set; } = false;

    public string LogFile { get; set; } = "sniper.log";

    [JsonIgnore]
    public string ConfigPath { get; set; } = "config.json";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static Config Load(string path)
    {
        if (!File.Exists(path))
        {
            var fresh = new Config { ConfigPath = path };
            File.WriteAllText(path, JsonSerializer.Serialize(fresh, WriteOptions));
            Log.Warn($"no config at {path} - wrote a blank one. Put your token in it and run again.");
            Environment.Exit(2);
        }

        string text = File.ReadAllText(path);
        Config? loaded;
        try
        {
            loaded = JsonSerializer.Deserialize<Config>(text, ReadOptions);
        }
        catch (JsonException ex)
        {
            Log.Error($"config is not valid JSON: {ex.Message}");
            Environment.Exit(2);
            return null!;
        }

        if (loaded is null)
        {
            Log.Error("config came back empty");
            Environment.Exit(2);
            return null!;
        }

        loaded.ConfigPath = path;
        return loaded;
    }

    /// <summary>Everything that would stop the run, checked once, before connecting.</summary>
    public List<string> Problems()
    {
        var problems = new List<string>();

        string token = Token.Trim();
        if (token.Length == 0)
        {
            problems.Add("token is empty");
        }
        else
        {
            int dots = token.Count(c => c == '.');
            if (dots != 2)
            {
                problems.Add("token does not look like a Discord token (expects three dot-separated parts)");
            }
        }

        if (RedeemChannelId.Length > 0 && !RedeemChannelId.All(char.IsAsciiDigit))
        {
            problems.Add("redeemChannelId must be a numeric channel id, or empty");
        }

        if (SuperProperties.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(SuperProperties);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    problems.Add("superProperties is not a JSON object");
                }
            }
            catch (JsonException)
            {
                problems.Add("superProperties is not valid JSON - it should be the decoded value, not the base64");
            }
        }

        if (RedeemWorkers < 1 || RedeemWorkers > 4)
        {
            problems.Add("redeemWorkers must be between 1 and 4");
        }

        return problems;
    }

    [JsonIgnore]
    public string UserAgent =>
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) discord/1.0.9181 Chrome/128.0.6613.186 " +
        "Electron/32.2.7 Safari/537.36";
}
