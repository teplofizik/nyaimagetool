using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using NyaImageTool.Ui.Core;
using NyaImageTool.Ui.Core.Actions;
using NyaImageTool.Ui.Core.Models;

namespace NyaImageTool.Gui.Views
{
    /// <summary>SFTP / NFS / TFTP service control panel with TFTP image mappings.</summary>
    internal sealed class ServicesView : UserControl
    {
        private readonly MainWindow _host;
        private ImageWorkspace W => _host.Workspace;

        private ComboBox _serviceCombo;
        private string _selectedService = "sftp";

        private sealed class Card
        {
            public string Name;
            public Border Container;
            public Border StatusBadge;
            public TextBlock StatusText;
            public TextBlock NoteText;
            public Button StartButton;
            public Button StopButton;
            public List<Control> Inputs = new List<Control>();
        }

        private Card _sftp;
        private Card _nfs;
        private Card _tftp;
        private TextBox _sftpPort;
        private TextBox _nfsPort, _nfsMountPort, _nfsPortmap;
        private TextBox _tftpPort, _tftpDir, _tftpName, _tftpPath;
        private ComboBox _tftpSource;
        private ListBox _tftpList;
        private TextBlock _tftpEmpty;

        private readonly Dictionary<string, ServiceInfo> _infos = new Dictionary<string, ServiceInfo>(StringComparer.OrdinalIgnoreCase);

        public ServicesView(MainWindow Host)
        {
            _host = Host;
            Content = BuildContent();
        }

        // ------------------------------------------------------------------ layout

        private Control BuildContent()
        {
            var Panel = new StackPanel { Spacing = 12, Margin = new Thickness(8, 10, 12, 12) };

            // Top bar: active service chooser for menu actions + hint
            var Top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var TopText = new StackPanel { Spacing = 3 };
            TopText.Children.Add(UiTheme.Text("СЕТЕВЫЕ СЕРВИСЫ", 11, UiTheme.Accent, true));
            TopText.Children.Add(UiTheme.MutedText("Сервисы используют открытый в рабочей области образ: SFTP и NFS отдают текущую открытую ФС, TFTP — части образа и файлы. Меню «Сервисы» управляет выбранным ниже сервисом.", 12, true));
            Grid.SetColumn(TopText, 0);
            Top.Children.Add(TopText);

            _serviceCombo = new ComboBox
            {
                ItemsSource = new[] { "sftp", "nfs", "tftp" },
                SelectedIndex = 0,
                MinWidth = 130,
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _serviceCombo.SelectionChanged += (_, _) =>
            {
                if (_serviceCombo.SelectedItem is string S) _selectedService = S;
            };
            ToolTip.SetTip(_serviceCombo, "Сервис, которым управляют пункты меню «Сервисы» и общие горячие клавиши");
            Grid.SetColumn(_serviceCombo, 1);
            Top.Children.Add(_serviceCombo);
            Panel.Children.Add(Top);

            // SFTP card
            _sftpPort = InputBox("2222", 110);
            _sftp = BuildCard("sftp", "SFTP-сервер",
                "SSH/SFTP доступ к открытой файловой системе образа: просмотр каталогов, чтение и запись файлов, mkdir/rename/delete. Работает, пока сервис запущен; изменения попадают в образ после сохранения (Ctrl+S).",
                new[]
                {
                    LabeledRow("Порт", _sftpPort),
                    Note("Перед запуском откройте нужный узел ФС (двойной клик по узлу ФС в дереве). По умолчанию порт 2222, чтобы не требовать прав администратора."),
                });
            Panel.Children.Add(_sftp.Container);

            // NFS card
            _nfsPort = InputBox("2049", 110);
            _nfsMountPort = InputBox("20048", 110);
            _nfsPortmap = InputBox("0", 110);
            var NfsPorts = new WrapPanel { Orientation = Orientation.Horizontal };
            NfsPorts.Children.Add(LabeledRow("NFS порт", _nfsPort, 80));
            NfsPorts.Children.Add(LabeledRow("MOUNT порт", _nfsMountPort, 90));
            NfsPorts.Children.Add(LabeledRow("PORTMAP (0 = выкл.)", _nfsPortmap, 130));
            _nfs = BuildCard("nfs", "NFSv3-сервер",
                "Экспорт открытой файловой системы по NFSv3 (TCP/UDP) и MOUNT. Удобно для монтирования образа на Linux-хосте: mount -t nfs -o vers=3,port=2049,mountport=20048,nolock <ip>:/ /mnt/point.",
                new Control[]
                {
                    NfsPorts,
                    Note("PORTMAP по умолчанию выключен (0): современный mount с явными port/mountport работает без него. Для старых клиентов включите 111 (может потребоваться root).")
                });
            Panel.Children.Add(_nfs.Container);

            // TFTP card with mappings
            _tftpPort = InputBox("69", 110);
            _tftpDir = InputBox("", 0);
            ToolTip.SetTip(_tftpDir, "Локальный каталог, файлы из которого отдаёт TFTP");
            var BrowseDir = UiTheme.Button("…", false, "Выбрать каталог для TFTP");
            BrowseDir.Padding = new Thickness(9, 4);
            BrowseDir.Click += async (_, _) =>
            {
                var Dir = await _host.PickFolderAsync("Каталог для TFTP");
                if (!String.IsNullOrEmpty(Dir)) _tftpDir.Text = Dir;
            };
            var DirRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(_tftpDir, 0);
            DirRow.Children.Add(_tftpDir);
            Grid.SetColumn(BrowseDir, 1);
            BrowseDir.Margin = new Thickness(6, 0, 0, 0);
            DirRow.Children.Add(BrowseDir);

            _tftpName = InputBox("", 0);
            _tftpName.Watermark = "имя раздачи (например rootfs.cpio)";
            _tftpSource = new ComboBox
            {
                ItemsSource = new[] { "Текущий выбранный узел образа", "Файл на диске…", "loaded:fs (открытая ФС)", "loaded:kernel (выбранное ядро)", "loaded:dtb (выбранный DTB)" },
                SelectedIndex = 0,
                MinHeight = 32,
                FontSize = 12
            };
            _tftpSource.SelectionChanged += (_, _) => UpdateTftpSourceMode();
            _tftpPath = InputBox("", 0);
            _tftpPath.Watermark = "путь к локальному файлу";
            _tftpPath.IsVisible = false;
            var BrowseFile = UiTheme.Button("…", false, "Выбрать файл для раздачи");
            BrowseFile.Padding = new Thickness(9, 4);
            BrowseFile.IsVisible = false;
            BrowseFile.Click += async (_, _) =>
            {
                var File = await _host.PickOpenFileAsync("Файл для TFTP-раздачи");
                if (!String.IsNullOrEmpty(File)) _tftpPath.Text = File;
            };

            var AddMappingRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(_tftpName, 0);
            AddMappingRow.Children.Add(_tftpName);
            var AddBtn = UiTheme.Button("Добавить раздачу", true, "Зарегистрировать файл или узел образа для TFTP");
            AddBtn.Margin = new Thickness(8, 0, 0, 0);
            AddBtn.Click += async (_, _) => await AddTftpMappingFlowAsync();
            Grid.SetColumn(AddBtn, 1);
            AddMappingRow.Children.Add(AddBtn);

            var SourceRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            Grid.SetColumn(_tftpSource, 0);
            SourceRow.Children.Add(_tftpSource);
            Grid.SetColumn(_tftpPath, 1);
            _tftpPath.Margin = new Thickness(8, 0, 0, 0);
            SourceRow.Children.Add(_tftpPath);
            Grid.SetColumn(BrowseFile, 2);
            BrowseFile.Margin = new Thickness(6, 0, 0, 0);
            SourceRow.Children.Add(BrowseFile);

            _tftpList = new ListBox
            {
                Background = UiTheme.CardAlt,
                BorderBrush = UiTheme.Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(3),
                MinHeight = 86,
                MaxHeight = 170
            };
            _tftpEmpty = UiTheme.MutedText("Раздачи не добавлены. Например, укажите имя «rootfs» и оставьте «Текущий выбранный узел» — будет отдан raw-блоб выбранного узла (ФС/ядра/DTB/контейнера).", 11, true);
            var RemoveBtn = UiTheme.Button("Удалить выбранную раздачу", false, "Убрать раздачу из TFTP");
            RemoveBtn.HorizontalAlignment = HorizontalAlignment.Left;
            RemoveBtn.Click += async (_, _) => await RemoveTftpMappingFlowAsync();

            _tftp = BuildCard("tftp", "TFTP-сервер",
                "Отдаёт файлы из указанного каталога и зарегистрированные раздачи (части образа). По умолчанию UDP 69; на Linux порт <1024 требует прав root — укажите 6969 и соответствующий порт на клиенте.",
                new[]
                {
                    LabeledRow("Порт (UDP)", _tftpPort),
                    LabeledRow("Каталог", DirRow),
                    Note("Раздачи для TFTP (части образа):"),
                    AddMappingRow,
                    SourceRow,
                    _tftpList,
                    _tftpEmpty,
                    RemoveBtn
                });
            Panel.Children.Add(_tftp.Container);

            return new ScrollViewer { Content = Panel };
        }

        private TextBox InputBox(string Text, double Width)
        {
            return new TextBox
            {
                Text = Text,
                FontSize = 12,
                MinHeight = 30,
                Width = Width > 0 ? Width : Double.NaN,
                HorizontalAlignment = Width > 0 ? HorizontalAlignment.Left : HorizontalAlignment.Stretch
            };
        }

        private static TextBlock Note(string Text)
        {
            var Block = UiTheme.MutedText(Text, 11, true);
            Block.Margin = new Thickness(0, 2, 0, 2);
            return Block;
        }

        private static Control LabeledRow(string Label, Control Input, double LabelWidth = 110)
        {
            var Grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions($"{LabelWidth},*"),
                Margin = new Thickness(0, 2, 12, 2)
            };
            var L = UiTheme.MutedText(Label, 12);
            L.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(L, 0);
            Grid.Children.Add(L);
            Grid.SetColumn(Input, 1);
            Grid.Children.Add(Input);
            return Grid;
        }

        private Card BuildCard(string Name, string Title, string Description, IEnumerable<Control> Inputs)
        {
            var Card = new Card { Name = Name };
            var Stack = new StackPanel { Spacing = 8 };

            var Header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            Card.StatusBadge = UiTheme.Badge("ПРОВЕРКА", new SolidColorBrush(Color.Parse("#2B3648")), UiTheme.Muted);
            Card.StatusBadge.Margin = new Thickness(0, 0, 10, 0);
            Grid.SetColumn(Card.StatusBadge, 0);
            Header.Children.Add(Card.StatusBadge);

            var TitleBlock = UiTheme.Text(Title, 16, UiTheme.TextBrush, true);
            Grid.SetColumn(TitleBlock, 1);
            Header.Children.Add(TitleBlock);

            var Buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            Card.StartButton = UiTheme.Button("Запустить", true, "Запустить сервис");
            Card.StartButton.Click += async (_, _) => await StartServiceByNameAsync(Name);
            Card.StopButton = UiTheme.Button("Остановить", false, "Остановить сервис");
            Card.StopButton.Click += async (_, _) => await StopServiceByNameAsync(Name);
            Buttons.Children.Add(Card.StartButton);
            Buttons.Children.Add(Card.StopButton);
            Grid.SetColumn(Buttons, 2);
            Header.Children.Add(Buttons);
            Stack.Children.Add(Header);

            Stack.Children.Add(UiTheme.Text(Description, 12, UiTheme.Muted, false, false, true));

            var InputPanel = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 0) };
            foreach (var Input in Inputs)
            {
                InputPanel.Children.Add(Input);
                CollectInputs(Input, Card.Inputs);
            }
            Stack.Children.Add(InputPanel);

            Card.NoteText = UiTheme.MutedText("", 11, true);
            Stack.Children.Add(Card.NoteText);

            var Border = UiTheme.CardBox(Stack, 16);
            // Keep a reference from the card to its container border.
            Border.Tag = Card;
            Card.Container = Border;
            return Card;
        }

        private static void CollectInputs(Control Control, List<Control> Target)
        {
            // Top-level inputs are enabled/disabled as a group; buttons are managed separately.
            if ((Control is TextBox) || (Control is ComboBox) || (Control is ListBox))
                Target.Add(Control);
        }

        private void UpdateTftpSourceMode()
        {
            var Mode = _tftpSource.SelectedIndex;
            bool FileMode = Mode == 1;
            _tftpPath.IsVisible = FileMode;
            if (_tftpPath.Parent is Control Parent)
            {
                // Browse button is the third child of the source row.
                if (Parent is Grid G && G.Children.Count >= 3)
                    G.Children[2].IsVisible = FileMode;
            }
            if (FileMode) _tftpPath.Width = Double.NaN; else _tftpPath.Width = 0;
        }

        // ------------------------------------------------------------------ refresh

        internal void RefreshFromWorkspace()
        {
            if (_serviceCombo == null) return;

            _infos.Clear();
            foreach (var Info in W.GetServiceInfos())
                _infos[Info.Name] = Info;

            UpdateCard(_sftp, "sftp");
            UpdateCard(_nfs, "nfs");
            UpdateCard(_tftp, "tftp");

            if (_tftpDir != null && !_tftpDir.IsFocused)
                _tftpDir.Text = W.TftpDirectory ?? "";

            // TFTP mappings
            var Mappings = W.TftpMappings;
            var Items = new List<ListBoxItem>();
            foreach (var M in Mappings)
            {
                var Row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                Row.Children.Add(UiTheme.Text(M.Name, 12, UiTheme.TextBrush, true, true));
                Row.Children.Add(UiTheme.Text("→ " + M.Description, 12, UiTheme.Muted, false, true));
                Items.Add(new ListBoxItem
                {
                    Content = Row,
                    Tag = M.Name,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6, 4)
                });
            }
            _tftpList.ItemsSource = Items;
            _tftpList.IsVisible = Items.Count > 0;
            _tftpEmpty.IsVisible = Items.Count == 0;

            bool SftpAvailable = _infos.TryGetValue("sftp", out var Sftp) && Sftp.Available;
            if (!SftpAvailable)
                _sftp.NoteText.Text = "Плагин NyaFsSftp не загружен. Соберите решение целиком или скопируйте NyaFsSftp.dll (и зависимости) в каталог plugins рядом с приложением.";
            else if (String.IsNullOrEmpty(W.PluginDirectory))
                _sftp.NoteText.Text = "Каталог plugins не найден рядом с приложением — внешние сервисные плагины недоступны.";
            else
                _sftp.NoteText.Text = String.IsNullOrEmpty(W.PluginDirectory)
                    ? "Каталог plugins не найден рядом с приложением — внешние сервисные плагины недоступны."
                    : $"Плагины загружены из: {W.PluginDirectory}";

            if (!(_infos.TryGetValue("nfs", out var Nfs) && Nfs.Available))
                _nfs.NoteText.Text = "Плагин NyaFsNfs не загружен — скопируйте его DLL в каталог plugins.";
            if (!(_infos.TryGetValue("tftp", out var Tftp) && Tftp.Available))
                _tftp.NoteText.Text = "Плагин NyaFsTftp не загружен — скопируйте его DLL (и Tftp.Net.dll) в каталог plugins.";

            UpdateButtons();
        }

        private void UpdateCard(Card Card, string Name)
        {
            bool Available = _infos.TryGetValue(Name, out var Info) && Info.Available;
            bool Running = Available && Info.Running;
            bool HasImage = W.HasImage;

            if (!Available)
            {
                Card.StatusBadge.Background = new SolidColorBrush(Color.Parse("#4A2329"));
                Card.StatusText = null;
                (Card.StatusBadge.Child as TextBlock).Text = "ПЛАГИН НЕ ЗАГРУЖЕН";
                (Card.StatusBadge.Child as TextBlock).Foreground = UiTheme.Red;
            }
            else if (Running)
            {
                Card.StatusBadge.Background = new SolidColorBrush(Color.Parse("#174D42"));
                (Card.StatusBadge.Child as TextBlock).Text = "РАБОТАЕТ";
                (Card.StatusBadge.Child as TextBlock).Foreground = UiTheme.Green;
            }
            else
            {
                Card.StatusBadge.Background = new SolidColorBrush(Color.Parse("#2B3648"));
                (Card.StatusBadge.Child as TextBlock).Text = "ОСТАНОВЛЕН";
                (Card.StatusBadge.Child as TextBlock).Foreground = UiTheme.Muted;
            }

            Card.StartButton.IsEnabled = Available && !Running && HasImage && !_host.IsBusy;
            Card.StopButton.IsEnabled = Available && Running && !_host.IsBusy;
            foreach (var Input in Card.Inputs)
                Input.IsEnabled = Available && !Running && !_host.IsBusy;
        }

        private void UpdateButtons()
        {
            UpdateCard(_sftp, "sftp");
            UpdateCard(_nfs, "nfs");
            UpdateCard(_tftp, "tftp");
        }

        // ------------------------------------------------------------------ actions

        internal async Task ExecuteActionAsync(string Id)
        {
            switch (Id)
            {
                case WorkspaceActionIds.ServiceRefresh:
                    RefreshFromWorkspace();
                    _host.SetStatus("Состояние сервисов обновлено", false, true);
                    return;
                case WorkspaceActionIds.ServiceStart:
                    await StartServiceByNameAsync(_selectedService);
                    return;
                case WorkspaceActionIds.ServiceStop:
                    await StopServiceByNameAsync(_selectedService);
                    return;
            }
        }

        private async Task StartServiceByNameAsync(string Name)
        {
            if (!W.HasImage)
            {
                _host.SetStatus("Сначала откройте образ", true, false);
                return;
            }
            if (!(_infos.TryGetValue(Name, out var Info) && Info.Available))
            {
                _host.SetStatus($"Сервис '{Name}' недоступен: плагин не загружен", true, false);
                return;
            }
            if (Name != "tftp" && !W.HasOpenedFilesystem)
            {
                _host.SetStatus("Сначала откройте нужную ФС: двойной клик по узлу ФС в дереве (или «Открыть узел»)", true, false);
                return;
            }

            var Request = new ServiceRequest { Name = Name };
            if (Name == "sftp")
            {
                if (!TryPort(_sftpPort, "SFTP", 1, out var Port)) return;
                Request.Port = Port;
            }
            else if (Name == "nfs")
            {
                if (!TryPort(_nfsPort, "NFS", 1, out var Port)) return;
                if (!TryPort(_nfsMountPort, "MOUNT", 1, out var MountPort)) return;
                if (!TryPort(_nfsPortmap, "PORTMAP", 0, out var PortmapPort)) return;
                Request.Port = Port;
                Request.MountPort = MountPort;
                Request.PortmapPort = PortmapPort;
            }
            else if (Name == "tftp")
            {
                if (!TryPort(_tftpPort, "TFTP", 1, out var Port)) return;
                Request.Port = Port;
                var Dir = (_tftpDir.Text ?? "").Trim();
                if (Dir.Length > 0)
                {
                    if (!Directory.Exists(Dir))
                    {
                        _host.SetStatus($"Каталог для TFTP не найден: {Dir}", true, false);
                        return;
                    }
                    Request.Directory = Dir;
                }
            }

            await _host.RunWorkspaceAsync($"Запуск сервиса {Name.ToUpperInvariant()}…", () => W.StartService(Request));
        }

        private async Task StopServiceByNameAsync(string Name)
        {
            await _host.RunWorkspaceAsync($"Остановка сервиса {Name.ToUpperInvariant()}…", () => W.StopService(Name));
        }

        private bool TryPort(TextBox Box, string Label, int Min, out int Port)
        {
            Port = 0;
            var Text = (Box.Text ?? "").Trim();
            if (!Int32.TryParse(Text, out Port) || (Port < Min) || (Port > 65535))
            {
                _host.SetStatus($"{Label}: укажите порт числом от {Min} до 65535 (сейчас «{Text}»)", true, false);
                Box.Focus();
                return false;
            }
            return true;
        }

        private async Task AddTftpMappingFlowAsync()
        {
            var Name = (_tftpName.Text ?? "").Trim();
            if (Name.Length == 0)
            {
                _host.SetStatus("Укажите имя TFTP-раздачи", true, false);
                _tftpName.Focus();
                return;
            }

            var Mode = _tftpSource.SelectedIndex;
            string Source;
            if (Mode == 0)
            {
                var NodePath = W.SelectedNodePath ?? "";
                var Node = W.SelectedItem;
                if (W.HasImage && String.IsNullOrEmpty(NodePath) && Node == null)
                {
                    _host.SetStatus("В дереве не выбран узел образа", true, false);
                    return;
                }
                Source = null; // use AddTftpNodeMapping
            }
            else if (Mode == 1)
            {
                Source = (_tftpPath.Text ?? "").Trim();
                if (Source.Length == 0 || !File.Exists(Source))
                {
                    _host.SetStatus("Укажите существующий локальный файл для TFTP-раздачи", true, false);
                    return;
                }
            }
            else
            {
                var Tokens = new[] { "", "", "loaded:fs", "loaded:kernel", "loaded:dtb" };
                Source = Tokens[Math.Min(Mode, Tokens.Length - 1)];
            }

            var NodeSelectedPath = W.SelectedNodePath ?? "";
            OperationResult Res;
            if (Mode == 0)
                Res = await _host.RunWorkspaceAsync("Подготовка TFTP-раздачи…", () => W.AddTftpNodeMapping(Name, NodeSelectedPath));
            else
            {
                var Src = Source;
                Res = await _host.RunWorkspaceAsync("Регистрация TFTP-раздачи…", () => W.AddTftpMapping(Name, Src));
            }
            if (Res.Success)
            {
                _tftpName.Text = "";
                _tftpPath.Text = "";
            }
        }

        private async Task RemoveTftpMappingFlowAsync()
        {
            var Name = (_tftpList.SelectedItem as ListBoxItem)?.Tag as string;
            if (String.IsNullOrEmpty(Name))
            {
                _host.SetStatus("Выберите раздачу в списке", true, false);
                return;
            }
            await _host.RunWorkspaceAsync("Удаление TFTP-раздачи…", () => W.RemoveTftpMapping(Name));
        }
    }
}
