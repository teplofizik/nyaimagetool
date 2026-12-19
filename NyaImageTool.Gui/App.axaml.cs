using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace NyaImageTool.Gui
{
    public partial class App : Application
    {
        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime Desktop)
            {
                var Initial = Desktop.Args?.FirstOrDefault(A => !String.IsNullOrWhiteSpace(A) && !A.StartsWith("-", StringComparison.Ordinal));
                Desktop.MainWindow = new MainWindow(Initial);
            }

            base.OnFrameworkInitializationCompleted();
        }
    }
}
