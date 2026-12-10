using System.Text;

namespace LutSwitch;

static class Log
{
    static readonly object Gate = new();
    public static string FilePath { get; } = Path.Combine(AppContext.BaseDirectory, "lutswitch.log");

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg) => Write("ERR ", msg);

    static void Write(string level, string msg)
    {
        lock (Gate)
        {
            try
            {
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 1_000_000)
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {msg}{Environment.NewLine}", Encoding.UTF8);
            }
            catch { /* le journal ne doit jamais faire planter l'appli */ }
        }
    }
}
