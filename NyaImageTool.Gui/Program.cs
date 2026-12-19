using Avalonia;
using Avalonia.Logging;
using System;

namespace NyaImageTool.Gui
{
    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            }
            catch (Exception E)
            {
                Console.Error.WriteLine(E);
                return 1;
            }
        }

        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .LogToTrace(LogEventLevel.Warning);
    }
}
