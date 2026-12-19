using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using NyaImageTool.Ui.Core;
using NyaImageTool.Ui.Core.Models;

namespace NyaImageTool.Gui.Views
{
    /// <summary>Kernel inspector: banner/version, vermagic, config, features and initramfs.</summary>
    internal sealed class KernelView : UserControl
    {
        private readonly MainWindow _host;
        private ImageWorkspace W => _host.Workspace;

        private StackPanel _contentPanel;
        private KernelInfoView _info;
        private string _fullConfig = "";
        private TextBox _configBox;
        private TextBox _configSearch;

        public string NodePath { get; private set; }
        public bool HasInfo => _info != null;

        public KernelView(MainWindow Host)
        {
            _host = Host;
            Content = new ScrollViewer
            {
                Content = _contentPanel = new StackPanel { Spacing = 12, Margin = new Thickness(4, 10, 12, 12) }
            };
            ShowEmpty();
        }

        internal void Clear()
        {
            _info = null;
            NodePath = null;
            _fullConfig = "";
            _configBox = null;
            _configSearch = null;
            ShowEmpty();
        }

        internal void RefreshFromWorkspace()
        {
            if (!W.HasImage && _info != null)
                Clear();
        }

        internal void ShowInfo(string NodePath, KernelInfoView Info)
        {
            this.NodePath = NodePath;
            _info = Info;
            _fullConfig = Info.Config ?? "";
            Rebuild();
        }

        private void ShowEmpty()
        {
            _contentPanel.Children.Clear();
            var Panel = new StackPanel { Spacing = 10 };
            Panel.Children.Add(UiTheme.Text("Просмотр ядра", 22, UiTheme.TextBrush, true));
            Panel.Children.Add(UiTheme.Text("Выберите узел ядра в дереве образа и нажмите «Открыть узел» (F4) или дважды кликните по нему.\n\nБудут показаны версия и banner, vermagic, встроенная командная строка, .config (если включён CONFIG_IKCONFIG), признаки и встроенный initramfs.", 13, UiTheme.Muted, false, false, true));
            _contentPanel.Children.Add(UiTheme.CardBox(Panel, 20));
        }

        private void Rebuild()
        {
            if (_info == null) { ShowEmpty(); return; }
            var Info = _info;
            _contentPanel.Children.Clear();

            // Header
            var Header = new StackPanel { Spacing = 8 };
            var TitleRow = new WrapPanel { Orientation = Orientation.Horizontal };
            TitleRow.Children.Add(UiTheme.Badge("ЯДРО", new SolidColorBrush(Color.Parse("#47307A")), new SolidColorBrush(Color.Parse("#DAC5FF"))));
            var Title = UiTheme.Text(String.IsNullOrEmpty(Info.Version) ? "Версия не определена" : "Linux " + Info.Version, 22, UiTheme.TextBrush, true);
            Title.Margin = new Thickness(10, 0, 10, 0);
            TitleRow.Children.Add(Title);
            foreach (var Chip in new[] { Info.Architecture, Info.OperatingSystem, Info.Compression })
            {
                var Text = Friendly(Chip);
                if (String.IsNullOrEmpty(Text) || Text == "—" || Text == "NONE") continue;
                var B = UiTheme.Badge(Text, new SolidColorBrush(Color.Parse("#2B3648")), UiTheme.TextBrush);
                B.Margin = new Thickness(0, 0, 6, 0);
                TitleRow.Children.Add(B);
            }
            Header.Children.Add(TitleRow);
            if (!String.IsNullOrEmpty(Info.Banner))
                Header.Children.Add(UiTheme.Text(Info.Banner, 13, UiTheme.Muted, false, true, true));
            _contentPanel.Children.Add(UiTheme.CardBox(Header));

            // Facts
            var Facts = new StackPanel { Spacing = 6 };
            Facts.Children.Add(UiTheme.Text("ПАРАМЕТРЫ", 11, UiTheme.Accent, true));
            var Grid = new Grid { ColumnDefinitions = new ColumnDefinitions("170,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto") };
            int R = 0;
            void Add(string Key, string Value, bool Mono = true, bool Wrap = false)
            {
                var K = UiTheme.MutedText(Key, 12);
                K.Margin = new Thickness(0, 3, 10, 3);
                var V = UiTheme.Text(String.IsNullOrEmpty(Value) ? "—" : Value, 12, UiTheme.TextBrush, false, Mono, Wrap);
                V.Margin = new Thickness(0, 3, 0, 3);
                Grid.SetRow(K, R); Grid.SetColumn(K, 0);
                Grid.SetRow(V, R); Grid.SetColumn(V, 1);
                Grid.Children.Add(K); Grid.Children.Add(V);
                R++;
            }
            Add("Version", Info.Version);
            Add("Build", Info.Build, false, true);
            Add("Vermagic", Info.VerMagic);
            Add("Cmdline", String.IsNullOrEmpty(Info.CommandLine) ? "(не задана)" : Info.CommandLine, true, true);
            Add("Формат ядра", String.IsNullOrEmpty(Info.Format) ? Info.Type : $"{Info.Format} · {Info.Type}");
            Add("Load / Entry", $"0x{Info.LoadAddress:x} / 0x{Info.EntryPoint:x}");
            if (Info.HasInitramfs)
            {
                var Init = $"есть · {Info.InitramfsCompression} · файлов: {Info.InitramfsFiles} · " +
                    $"{UiTheme.FormatSize(Info.InitramfsSize)}" +
                    (Info.InitramfsOffset >= 0 ? $" · @ 0x{Info.InitramfsOffset:x}" : "");
                Add("Initramfs", Init, true, true);
            }
            else
            {
                Add("Initramfs", "не найден");
            }
            Add("Встроенный .config", Info.HasConfig ? $"есть · строк: {Info.ConfigLineCount}" : "нет (CONFIG_IKCONFIG отключён)");
            Grid.RowDefinitions = new RowDefinitions(String.Join(",", Enumerable.Repeat("Auto", Math.Max(1, R))));
            Facts.Children.Add(Grid);
            _contentPanel.Children.Add(UiTheme.CardBox(Facts));

            // Features
            if (Info.Features != null && Info.Features.Length > 0)
            {
                var FeaturesPanel = new StackPanel { Spacing = 8 };
                FeaturesPanel.Children.Add(UiTheme.Text("ПРИЗНАКИ ЯДРА", 11, UiTheme.Accent, true));
                var Wrap = new WrapPanel { Orientation = Orientation.Horizontal };
                foreach (var F in Info.Features)
                {
                    var Chip = UiTheme.Badge(F, new SolidColorBrush(Color.Parse("#233247")), UiTheme.TextBrush);
                    Chip.Margin = new Thickness(0, 0, 6, 6);
                    Wrap.Children.Add(Chip);
                }
                FeaturesPanel.Children.Add(Wrap);
                _contentPanel.Children.Add(UiTheme.CardBox(FeaturesPanel));
            }

            // Config
            if (Info.HasConfig)
            {
                var ConfigPanel = new StackPanel { Spacing = 8 };
                var ConfigHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
                var TitleBlock = UiTheme.Text($"ВСТРОЕННЫЙ .CONFIG · строк: {Info.ConfigLineCount}", 11, UiTheme.Accent, true);
                Grid.SetColumn(TitleBlock, 0);
                ConfigHeader.Children.Add(TitleBlock);

                var ExportConfig = UiTheme.Button("Экспорт .config…", false, "Сохранить встроенный конфиг в файл");
                ExportConfig.Margin = new Thickness(8, 0, 0, 0);
                ExportConfig.Click += async (_, _) => await ExportConfigAsync();
                Grid.SetColumn(ExportConfig, 1);
                ConfigHeader.Children.Add(ExportConfig);

                var ExportInit = UiTheme.Button("Экспорт initramfs…", false, "Сохранить распакованный встроенный initramfs (cpio)");
                ExportInit.Margin = new Thickness(8, 0, 0, 0);
                ExportInit.IsEnabled = Info.HasInitramfs;
                ExportInit.Click += async (_, _) => await ExportInitramfsAsync();
                Grid.SetColumn(ExportInit, 2);
                ConfigHeader.Children.Add(ExportInit);
                ConfigPanel.Children.Add(ConfigHeader);

                _configSearch = new TextBox
                {
                    Watermark = "Фильтр строк .config (например, CONFIG_MMC или =y)…",
                    FontSize = 12,
                    MinHeight = 32
                };
                _configSearch.TextChanged += (_, _) => UpdateConfigText();
                ConfigPanel.Children.Add(_configSearch);

                _configBox = new TextBox
                {
                    Text = _fullConfig,
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.NoWrap,
                    FontFamily = UiTheme.MonoFont,
                    FontSize = 12,
                    Height = 340,
                    Background = UiTheme.CardAlt,
                    BorderBrush = UiTheme.Border,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    VerticalContentAlignment = VerticalAlignment.Top
                };
                ScrollViewer.SetHorizontalScrollBarVisibility(_configBox, ScrollBarVisibility.Auto);
                ScrollViewer.SetVerticalScrollBarVisibility(_configBox, ScrollBarVisibility.Auto);
                ConfigPanel.Children.Add(_configBox);
                _contentPanel.Children.Add(UiTheme.CardBox(ConfigPanel));
            }
            else if (Info.HasInitramfs)
            {
                var ExportInit = UiTheme.Button("Экспорт initramfs…", false, "Сохранить распакованный встроенный initramfs (cpio)");
                ExportInit.HorizontalAlignment = HorizontalAlignment.Left;
                ExportInit.Click += async (_, _) => await ExportInitramfsAsync();
                _contentPanel.Children.Add(UiTheme.CardBox(ExportInit));
            }
        }

        private void UpdateConfigText()
        {
            if (_configBox == null) return;
            var Filter = (_configSearch?.Text ?? "").Trim();
            if (Filter.Length == 0)
            {
                _configBox.Text = _fullConfig;
                return;
            }
            var Lines = (_fullConfig ?? "").Split('\n').Where(L => L.IndexOf(Filter, StringComparison.OrdinalIgnoreCase) >= 0);
            _configBox.Text = String.Join("\n", Lines);
        }

        private async Task ExportConfigAsync()
        {
            if ((_info == null) || !_info.HasConfig) return;
            var Dest = await _host.PickSaveFileAsync("Экспорт .config", "kernel.config", "config");
            if (String.IsNullOrEmpty(Dest)) return;
            await _host.RunWorkspaceAsync("Экспорт .config…", () => W.ExportKernelConfig(Dest));
        }

        private async Task ExportInitramfsAsync()
        {
            if ((_info == null) || !_info.HasInitramfs) return;
            var Dest = await _host.PickSaveFileAsync("Экспорт initramfs", "initramfs.cpio", "cpio");
            if (String.IsNullOrEmpty(Dest)) return;
            await _host.RunWorkspaceAsync("Экспорт initramfs…", () => W.ExportKernelInitramfs(Dest));
        }

        private static string Friendly(string Value)
        {
            if (String.IsNullOrEmpty(Value) || Value.EndsWith("INVALID", StringComparison.OrdinalIgnoreCase))
                return "";
            return Value.Replace("IH_ARCH_", "").Replace("IH_OS_", "").Replace("IH_TYPE_", "").Replace("IH_COMP_", "").Replace("IH_TYPE_", "");
        }
    }
}
