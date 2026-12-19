using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace NyaImageTool.Gui
{
    /// <summary>Small shared palette/factory for the code-built Avalonia UI.</summary>
    internal static class UiTheme
    {
        public static readonly Color BgColor = Color.Parse("#0F141C");
        public static readonly Color PanelColor = Color.Parse("#161D28");
        public static readonly Color CardColor = Color.Parse("#1C2533");
        public static readonly Color CardAltColor = Color.Parse("#212C3D");
        public static readonly Color BorderColor = Color.Parse("#2C394E");
        public static readonly Color TextColor = Color.Parse("#E8EEF7");
        public static readonly Color MutedColor = Color.Parse("#8FA1B9");
        public static readonly Color AccentColor = Color.Parse("#4C9AFF");
        public static readonly Color AccentDarkColor = Color.Parse("#2563C4");
        public static readonly Color GreenColor = Color.Parse("#38D39F");
        public static readonly Color OrangeColor = Color.Parse("#FFB454");
        public static readonly Color RedColor = Color.Parse("#FF6B7A");
        public static readonly Color PurpleColor = Color.Parse("#B18CFF");
        public static readonly Color CyanColor = Color.Parse("#4DD0E1");

        public static readonly IBrush Bg = new SolidColorBrush(BgColor);
        public static readonly IBrush Panel = new SolidColorBrush(PanelColor);
        public static readonly IBrush Card = new SolidColorBrush(CardColor);
        public static readonly IBrush CardAlt = new SolidColorBrush(CardAltColor);
        public static readonly IBrush Border = new SolidColorBrush(BorderColor);
        public static readonly IBrush TextBrush = new SolidColorBrush(TextColor);
        public static readonly IBrush Muted = new SolidColorBrush(MutedColor);
        public static readonly IBrush Accent = new SolidColorBrush(AccentColor);
        public static readonly IBrush AccentDark = new SolidColorBrush(AccentDarkColor);
        public static readonly IBrush Green = new SolidColorBrush(GreenColor);
        public static readonly IBrush Orange = new SolidColorBrush(OrangeColor);
        public static readonly IBrush Red = new SolidColorBrush(RedColor);
        public static readonly IBrush Purple = new SolidColorBrush(PurpleColor);
        public static readonly IBrush Cyan = new SolidColorBrush(CyanColor);

        public static readonly FontFamily MonoFont =
            new FontFamily("Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, monospace");

        public static TextBlock Text(string Text, double Size = 13, IBrush Brush = null, bool Bold = false,
            bool Mono = false, bool Wrap = false)
        {
            var Block = new TextBlock
            {
                Text = Text ?? "",
                FontSize = Size,
                Foreground = Brush ?? TextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = Bold ? FontWeight.SemiBold : FontWeight.Normal
            };
            if (Mono) Block.FontFamily = MonoFont;
            if (Wrap) Block.TextWrapping = TextWrapping.Wrap;
            return Block;
        }

        public static TextBlock MutedText(string Value, double Size = 12, bool Wrap = false) =>
            Text(Value, Size, Muted, false, false, Wrap);

        public static Button Button(string Text, bool Primary = false, string Tooltip = null)
        {
            var Btn = new Button
            {
                Content = Text,
                Padding = new Thickness(12, 6),
                MinHeight = 32,
                CornerRadius = new CornerRadius(7),
                FontSize = 13,
                Background = Primary ? Accent : CardAlt,
                Foreground = Primary ? Brushes.White : TextBrush,
                BorderBrush = Primary ? Accent : Border,
                BorderThickness = new Thickness(1),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            if (!string.IsNullOrEmpty(Tooltip))
                ToolTip.SetTip(Btn, Tooltip);
            return Btn;
        }

        public static Button LinkButton(string Text, string Tooltip = null)
        {
            var Btn = Button(Text, false, Tooltip);
            Btn.Padding = new Thickness(8, 4);
            Btn.MinHeight = 26;
            Btn.FontSize = 12;
            Btn.Background = Brushes.Transparent;
            Btn.BorderBrush = Brushes.Transparent;
            Btn.Foreground = Accent;
            return Btn;
        }

        public static Border CardBox(Control Child, double Padding = 14, IBrush Background = null)
        {
            return new Border
            {
                Background = Background ?? Card,
                BorderBrush = Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(Padding),
                Child = Child
            };
        }

        public static Border Badge(string Text, IBrush Background, IBrush Foreground)
        {
            return new Border
            {
                Background = Background,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = Text,
                    FontSize = 10,
                    FontWeight = FontWeight.Bold,
                    Foreground = Foreground,
                    LetterSpacing = 0.4
                }
            };
        }

        public static (string Badge, IBrush Bg, IBrush Fg, string Label) CategoryStyle(
            NyaImageTool.Ui.Core.Models.ImageElementCategory Category)
        {
            switch (Category)
            {
                case Ui.Core.Models.ImageElementCategory.Filesystem:
                    return ("ФС", new SolidColorBrush(Color.Parse("#174D42")), new SolidColorBrush(Color.Parse("#8FF0C9")), "Файловая система");
                case Ui.Core.Models.ImageElementCategory.Kernel:
                    return ("ЯДРО", new SolidColorBrush(Color.Parse("#47307A")), new SolidColorBrush(Color.Parse("#DAC5FF")), "Ядро");
                case Ui.Core.Models.ImageElementCategory.Devtree:
                    return ("DTB", new SolidColorBrush(Color.Parse("#173F63")), new SolidColorBrush(Color.Parse("#A5DBFF")), "Device Tree");
                case Ui.Core.Models.ImageElementCategory.Bootloader:
                    return ("BOOT", new SolidColorBrush(Color.Parse("#613D14")), new SolidColorBrush(Color.Parse("#FFD39B")), "Загрузчик / контейнер");
                case Ui.Core.Models.ImageElementCategory.Container:
                    return ("КОНТ", new SolidColorBrush(Color.Parse("#333E52")), new SolidColorBrush(Color.Parse("#CBD5E6")), "Контейнер");
                default:
                    return ("RAW", new SolidColorBrush(Color.Parse("#343A46")), new SolidColorBrush(Color.Parse("#B6C0D2")), "Данные");
            }
        }

        public static string FormatSize(long Bytes)
        {
            if (Bytes < 0) return "—";
            if (Bytes < 1024) return $"{Bytes} Б";
            double V = Bytes;
            string[] Units = { "КиБ", "МиБ", "ГиБ", "ТиБ" };
            int U = -1;
            do
            {
                V /= 1024.0;
                U++;
            } while ((V >= 1024.0) && (U < Units.Length - 1));
            return $"{V:0.##} {Units[U]}";
        }

        public static string FormatHex(long Value) => Value < 0 ? "—" : $"0x{Value:x}";
    }
}
