using System.IO;

namespace ChatZ;

/// <summary>
/// Kratak dnevnik događaja oko Vibera (%LOCALAPPDATA%\ChatZ\viber.log),
/// da se posle zamrzavanja vidi šta mu je prethodilo. Bez sadržaja poruka.
/// </summary>
public static class ViberLog
{
    private const long MaxBytes = 256 * 1024;
    private static readonly object Gate = new();

    public static string FilePath { get; } = Path.Combine(AppSettings.DataDir, "viber.log");

    public static void Write(string text)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                {
                    string old = FilePath + ".1";
                    File.Copy(FilePath, old, true);
                    File.Delete(FilePath);
                }
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
