using System.Runtime.InteropServices;

namespace NitroSniper;

public static class Program
{
    private const string Banner = @"
   _  __ _ _
  | \| (_) |_ _ _ ___   ___ _ __  _ __ (_)_ __ ___ _ _
  | .` | |  _| '_/ _ \ / __| '_ \| '_ \| | '__/ _ \ '_|
  |_|\__|_|\__|_| \___/ \___|_| |_|_| |_|_|_|  \___/_|      nitro sniper 1.2
";

    public static async Task<int> Main(string[] args)
    {
        Console.Title = "Nitro Sniper";
        Log.Init("sniper.log");

        string configPath = "config.json";
        string? tokenOverride = null;
        bool checkOnly = false;
        bool whoAmI = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config" or "-c" when i + 1 < args.Length:
                    configPath = args[++i];
                    break;
                case "--token" or "-t" when i + 1 < args.Length:
                    tokenOverride = args[++i];
                    break;
                case "--check":
                    checkOnly = true;
                    break;
                case "--whoami":
                    whoAmI = true;
                    break;
                case "--help" or "-h":
                    PrintHelp();
                    return 0;
            }
        }

        Config config = Config.Load(configPath);
        if (!string.IsNullOrWhiteSpace(tokenOverride))
        {
            config.Token = tokenOverride;
        }

        var problems = config.Problems();
        if (problems.Count > 0)
        {
            Console.WriteLine(Banner);
            foreach (string problem in problems)
            {
                Log.Error(problem);
            }
            Log.Info($"edit {Path.GetFullPath(config.ConfigPath)} and run again");
            return 2;
        }

        Console.WriteLine(Banner);
        Log.Init(config.LogFile);

        if (checkOnly)
        {
            Log.Info("config is valid");
            return 0;
        }

        if (whoAmI)
        {
            using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var api = new DiscordApi(config);
            var me = await api.WhoAmIAsync(probe.Token).ConfigureAwait(false);
            if (!me.Ok)
            {
                Log.Error(me.Status == 401
                    ? "the token was rejected (401) - copy a fresh one from the browser"
                    : $"token check failed - HTTP {me.Status}: {me.Detail}");
                return 3;
            }
            Log.Info($"token is live - {me.Name} ({me.Id})");
            if (string.IsNullOrWhiteSpace(config.SuperProperties))
            {
                Log.Warn("no superProperties set - add the real blob before redeeming");
            }
            return 0;
        }

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Log.Info("stopping...");
            SafeCancel(cts);
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SafeCancel(cts);

        var sniper = new Sniper(config, cts);
        sniper.Start();

        if (string.IsNullOrWhiteSpace(config.SuperProperties))
        {
            Log.Warn("no superProperties set - Discord is much more likely to ask for a captcha on redeem");
        }
        if (string.IsNullOrWhiteSpace(config.RedeemChannelId))
        {
            using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var api = new DiscordApi(config);
            string? channel = await api.FirstDmChannelAsync(probe.Token).ConfigureAwait(false);
            if (channel is not null)
            {
                config.RedeemChannelId = channel;
                Log.Info($"using DM channel {channel} for the redeem body");
            }
            else
            {
                Log.Warn("no redeemChannelId set and no DM channel could be found - a channel id lowers the captcha rate");
            }
        }

        var gateway = new Gateway(config, sniper, cts);
        try
        {
            await gateway.RunAsync().ConfigureAwait(false);
        }
        finally
        {
            await gateway.DisposeAsync().ConfigureAwait(false);
        }

        Log.Info($"stopped - {sniper.Found} code(s) seen, {sniper.Won} redeemed");
        return 0;
    }

    private static void SafeCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // the run already finished; nothing left to stop
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine(Banner);
        Console.WriteLine("""
            usage: NitroSniper.exe [options]

              -c, --config <path>   config file to use        (default: config.json)
              -t, --token <token>   override the token in the config
                  --check           validate the config and exit
                  --whoami          check the token against Discord and exit
              -h, --help            this text

            The exe watches the Discord gateway and redeems gift links the moment
            they are posted, without a browser in the way. Nothing else runs, so
            there is nothing to render and nothing to click.

            Captcha: Discord only challenges the redeem call, and it challenges it
            far more often when the request does not look like the browser that
            owns the account. Paste the real X-Super-Properties into the config
            and leave validateBeforeRedeem on - a dead code that is never POSTed
            is a challenge that never happens.
            """);
    }
}
