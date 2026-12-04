using System.Text;

namespace NitroSniper;

/// <summary>Console + file output. Every line is stamped with the time it happened.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _file;
    private static bool _colour = true;

    public static void Init(string path)
    {
        try
        {
            _file = Path.GetFullPath(path);
            File.AppendAllText(_file, $"--- started {DateTime.Now:u} ---{Environment.NewLine}");
        }
        catch
        {
            _file = null;
        }

        if (Console.IsOutputRedirected)
        {
            _colour = false;
        }
        else
        {
            try
            {
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch
            {
                _colour = false;
            }
        }
    }

    private static void Write(string level, string text, ConsoleColor colour)
    {
        string stamp = DateTime.Now.ToString("HH:mm:ss.fff");
        string line = $"{stamp}  {level,-5}  {text}";

        lock (Gate)
        {
            if (_colour)
            {
                ConsoleColor previous = Console.ForegroundColor;
                Console.ForegroundColor = colour;
                Console.WriteLine(line);
                Console.ForegroundColor = previous;
            }
            else
            {
                Console.WriteLine(line);
            }

            if (_file is not null)
            {
                try
                {
                    File.AppendAllText(_file, line + Environment.NewLine);
                }
                catch
                {
                    // the log is a courtesy, never a reason to stop
                }
            }
        }
    }

    public static void Info(string text) => Write("info", text, ConsoleColor.Gray);
    public static void Code(string text) => Write("code", text, ConsoleColor.Cyan);
    public static void Good(string text) => Write("won", text, ConsoleColor.Green);
    public static void Warn(string text) => Write("warn", text, ConsoleColor.Yellow);
    public static void Error(string text) => Write("error", text, ConsoleColor.Red);
    public static void Debug(string text) => Write("debug", text, ConsoleColor.DarkGray);
}
