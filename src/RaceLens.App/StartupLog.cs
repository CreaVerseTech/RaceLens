using System;
using System.IO;

namespace RaceLens.App;

internal static class StartupLog
{
    private static readonly object Gate = new();

    public static string Path => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RaceLens", "startup.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                string dir = System.IO.Path.GetDirectoryName(Path)!;
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path, DateTime.Now.ToString("O") + " " + message + Environment.NewLine);
            }
        }
        catch
        {
        }
    }
}
