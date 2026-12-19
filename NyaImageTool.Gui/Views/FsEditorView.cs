using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using NyaImageTool.Ui.Core;
using NyaImageTool.Ui.Core.Actions;
using NyaImageTool.Ui.Core.Models;

namespace NyaImageTool.Gui.Views
{
    /// <summary>
    /// Two-panel filesystem editor (local files on the left, opened image filesystem on the
    /// right) with classic F5/F7/F2/F8 shortcuts, context menus and drag-and-drop.
    /// </summary>
    internal sealed class FsEditorView : UserControl
    {
        private enum Side { Local, Image }

        private readonly MainWindow _host;
        private ImageWorkspace W => _host.Workspace;

        private Border _localPanel;
        private Border _imagePanel;
        private TextBlock _localHeader;
        private TextBlock _imageHeader;
        private TextBox _localPathBox;
        private TextBlock _imagePathText;
        private ListBox _localList;
        private ListBox _imageList;
        private TextBlock _hintText;
        private Button _propsButton;

        private Side _active = Side.Local;
        private string _localPath = SafeUserHome();
        private string _imagePath = "/";
        private string _activeFsNode;
        private bool _updating;
        private List<LocalEntry> _localEntries = new List<LocalEntry>();
        private List<FsEntry> _imageEntries = new List<FsEntry>();

        // internal drag state (in-process panels)
        private Point _dragStart;
        private bool _dragArmed;
        private Side _dragSide;
        private (Side Side, List<string> Paths)? _dragPayload;

        private static string SafeUserHome()
        {
            try
            {
                var Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return String.IsNullOrEmpty(Home) ? "" : Home;
            }
            catch { return ""; }
        }

        public FsEditorView(MainWindow Host)
        {
            _host = Host;
            Content = BuildContent();
        }

        // ------------------------------------------------------------------ layout

        private Control BuildContent()
        {
            var Root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };

            _hintText = UiTheme.MutedText(
                "F5 — копировать в соседнюю панель   ·   F7 — создать папку   ·   F2 — переименовать   ·   F8 — удалить   ·   Backspace — вверх   ·   Tab — сменить панель   ·   Enter — войти в каталог",
                11, true);
            _hintText.Margin = new Thickness(8, 8, 12, 6);
            _hintText.VerticalAlignment = VerticalAlignment.Center;

            var TopBar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(_hintText, 0);
            TopBar.Children.Add(_hintText);

            _propsButton = UiTheme.Button("Свойства…  (Alt+Enter)", false,
                "Права (rwx + suid/sgid/sticky), владелец, группа, временные метки и xattr выбранного элемента образа");
            _propsButton.Margin = new Thickness(0, 6, 8, 2);
            _propsButton.IsEnabled = false;
            _propsButton.Click += async (_, _) => await ExecuteActionAsync(WorkspaceActionIds.FsProperties);
            Grid.SetColumn(_propsButton, 1);
            TopBar.Children.Add(_propsButton);

            Grid.SetRow(TopBar, 0);
            Root.Children.Add(TopBar);

            var Panels = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,10,*"),
                Margin = new Thickness(8, 2, 8, 8)
            };

            _localPanel = BuildPanel(true);
            Grid.SetColumn(_localPanel, 0);
            Panels.Children.Add(_localPanel);

            _imagePanel = BuildPanel(false);
            Grid.SetColumn(_imagePanel, 2);
            Panels.Children.Add(_imagePanel);

            Grid.SetRow(Panels, 1);
            Root.Children.Add(Panels);

            Root.AddHandler(KeyDownEvent, OnRootKeyDown, RoutingStrategies.Tunnel);
            return Root;
        }

        private Border BuildPanel(bool IsLocal)
        {
            var Layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
            var HeaderRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (IsLocal)
            {
                _localHeader = UiTheme.Text("ЛОКАЛЬНЫЕ ФАЙЛЫ", 11, UiTheme.TextBrush, true);
                HeaderRow.Children.Add(_localHeader);
                HeaderRow.Children.Add(UiTheme.MutedText("ваш компьютер", 11));
            }
            else
            {
                _imageHeader = UiTheme.Text("ФАЙЛЫ В ОБРАЗЕ", 11, UiTheme.TextBrush, true);
                HeaderRow.Children.Add(_imageHeader);
            }
            Grid.SetRow(HeaderRow, 0);
            Layout.Children.Add(HeaderRow);

            var PathRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                Margin = new Thickness(0, 8, 0, 8)
            };

            if (IsLocal)
            {
                _localPathBox = new TextBox
                {
                    Text = _localPath,
                    FontSize = 12,
                    MinHeight = 30,
                    Watermark = "Путь (Enter — перейти; пусто — список дисков)"
                };
                _localPathBox.KeyDown += (_, E) =>
                {
                    if (E.Key == Key.Enter)
                    {
                        E.Handled = true;
                        NavigateLocal(_localPathBox.Text);
                    }
                };
                Grid.SetColumn(_localPathBox, 0);
                PathRow.Children.Add(_localPathBox);
            }
            else
            {
                _imagePathText = UiTheme.Text("/", 12, UiTheme.TextBrush, true, true);
                _imagePathText.VerticalAlignment = VerticalAlignment.Center;
                _imagePathText.Margin = new Thickness(4, 0, 4, 0);
                _imagePathText.TextTrimming = TextTrimming.CharacterEllipsis;
                var PathBorder = new Border
                {
                    Background = UiTheme.CardAlt,
                    BorderBrush = UiTheme.Border,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    MinHeight = 30,
                    Child = _imagePathText
                };
                Grid.SetColumn(PathBorder, 0);
                PathRow.Children.Add(PathBorder);
            }

            var Up = UiTheme.Button("↑", false, "На уровень вверх");
            Up.Padding = new Thickness(10, 4);
            Up.Margin = new Thickness(6, 0, 0, 0);
            Up.Click += async (_, _) => await ExecuteActionAsync(WorkspaceActionIds.FsUp);
            Grid.SetColumn(Up, 1);
            PathRow.Children.Add(Up);

            var Refresh = UiTheme.Button("⟳", false, "Обновить панели");
            Refresh.Padding = new Thickness(10, 4);
            Refresh.Margin = new Thickness(6, 0, 0, 0);
            Refresh.Click += async (_, _) => await ExecuteActionAsync(WorkspaceActionIds.FsRefresh);
            Grid.SetColumn(Refresh, 2);
            PathRow.Children.Add(Refresh);

            Grid.SetRow(PathRow, 1);
            Layout.Children.Add(PathRow);

            var List = new ListBox
            {
                Background = UiTheme.CardAlt,
                BorderBrush = UiTheme.Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(3),
                SelectionMode = SelectionMode.Multiple
            };
            ScrollViewer.SetVerticalScrollBarVisibility(List, ScrollBarVisibility.Auto);
            if (IsLocal) _localList = List; else _imageList = List;

            // Tunnel handlers see pointer events before ListBox handles them for selection;
            // bubbling handlers registered with += never fired because ListBox marks the
            // press/move events as handled, so drag arming stayed false.
            List.AddHandler(PointerPressedEvent, OnListPointerPressed, RoutingStrategies.Tunnel);
            List.AddHandler(PointerMovedEvent, OnListPointerMoved, RoutingStrategies.Tunnel);
            List.AddHandler(PointerReleasedEvent, OnListPointerReleased, RoutingStrategies.Tunnel);
            List.SelectionChanged += (_, _) =>
            {
                if (_updating) return;
                if (List.SelectedItems != null && List.SelectedItems.Count > 0)
                    SetActive(IsLocal ? Side.Local : Side.Image);
            };
            List.DoubleTapped += async (_, E) =>
            {
                E.Handled = true;
                await EnterSelectedAsync(IsLocal ? Side.Local : Side.Image);
            };
            List.ContextMenu = BuildContextMenu(IsLocal ? Side.Local : Side.Image);

            DragDrop.SetAllowDrop(List, true);
            List.AddHandler(DragDrop.DragOverEvent, OnPanelDragOver);
            List.AddHandler(DragDrop.DropEvent, OnPanelDrop);

            Grid.SetRow(List, 2);
            Layout.Children.Add(List);

            var Border = new Border
            {
                Background = UiTheme.Panel,
                BorderBrush = UiTheme.Border,
                // Constant width on both panels: changing thickness on activation would shift
                // list rows under the pointer right when a drag starts.
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10),
                Child = Layout
            };
            DragDrop.SetAllowDrop(Border, true);
            Border.AddHandler(DragDrop.DragOverEvent, OnPanelDragOver);
            Border.AddHandler(DragDrop.DropEvent, OnPanelDrop);
            Border.AddHandler(PointerPressedEvent, (_, _) => SetActive(IsLocal ? Side.Local : Side.Image), RoutingStrategies.Tunnel);
            return Border;
        }

        private ContextMenu BuildContextMenu(Side ForSide)
        {
            var Menu = new ContextMenu();
            MenuItem Add(string Title, string ActionId)
            {
                var Item = new MenuItem { Header = Title };
                Item.Click += async (_, _) =>
                {
                    SetActive(ForSide);
                    await ExecuteActionAsync(ActionId);
                };
                Menu.Items.Add(Item);
                return Item;
            }
            if (ForSide == Side.Image)
            {
                Add("Свойства…   Alt+Enter", WorkspaceActionIds.FsProperties);
                Menu.Items.Add(new Separator());
            }
            Add("Копировать в соседнюю панель   F5", WorkspaceActionIds.FsCopy);
            Add("Создать папку…   F7", WorkspaceActionIds.FsMkdir);
            Add("Переименовать…   F2", WorkspaceActionIds.FsRename);
            Add("Удалить   F8", WorkspaceActionIds.FsDelete);
            Menu.Items.Add(new Separator());
            Add("На уровень вверх   Backspace", WorkspaceActionIds.FsUp);
            Add("Обновить   Ctrl+Shift+F5", WorkspaceActionIds.FsRefresh);
            Menu.Opening += (_, _) => SetActive(ForSide);
            return Menu;
        }

        // ------------------------------------------------------------------ workspace refresh

        internal void OnImageChanged()
        {
            _activeFsNode = null;
            _imagePath = "/";
            _imageEntries.Clear();
            if (_imageList != null) _imageList.ItemsSource = null;
            if (_imagePathText != null) _imagePathText.Text = "/";
        }

        internal void SetActiveFsNode(string NodePath)
        {
            if (!String.Equals(_activeFsNode, NodePath, StringComparison.Ordinal))
            {
                _activeFsNode = NodePath;
                _imagePath = "/";
            }
        }

        internal void RefreshFromWorkspace()
        {
            if ((_localList == null) || (_imageList == null)) return;
            _updating = true;
            try
            {
                if (!W.HasOpenedFilesystem)
                {
                    _activeFsNode = null;
                    _imagePath = "/";
                    _imageEntries.Clear();
                    _imageList.ItemsSource = null;
                    _imageHeader.Text = "ФАЙЛЫ В ОБРАЗЕ · ФС не открыта";
                    _imageHeader.Foreground = UiTheme.Muted;
                    ToolTip.SetTip(_imageHeader, "Выберите узел ФС в дереве и нажмите F4 / «Открыть узел»");
                    _imagePathText.Text = "—";
                    if (_propsButton != null) _propsButton.IsEnabled = false;
                    ReloadLocal();
                    return;
                }

                if (_propsButton != null) _propsButton.IsEnabled = true;
                var OpenPath = W.OpenedFilesystemNodePath ?? "";
                if (!String.Equals(OpenPath, _activeFsNode, StringComparison.Ordinal))
                {
                    _activeFsNode = OpenPath;
                    _imagePath = "/";
                }

                var Item = W.FindTreeItem(OpenPath);
                _imageHeader.Text = $"ФС · {(Item?.Format ?? "?")} · {Item?.Name ?? OpenPath}";
                _imageHeader.Foreground = UiTheme.Green;
                ToolTip.SetTip(_imageHeader, $"Открытый узел: {OpenPath}");

                ReloadLocal();
                if (!ReloadImage())
                {
                    _imagePath = "/";
                    ReloadImage();
                }
            }
            finally
            {
                _updating = false;
            }
        }

        private void SetActive(Side side)
        {
            if (_updating) return;
            bool Changed = _active != side;
            _active = side;
            UpdateActivePanel();
            if (Changed && _hintText != null)
                _hintText.Foreground = UiTheme.Muted;
        }

        private void UpdateActivePanel()
        {
            if (_localPanel == null) return;
            _localPanel.BorderBrush = _active == Side.Local ? UiTheme.Accent : UiTheme.Border;
            _imagePanel.BorderBrush = _active == Side.Image ? UiTheme.Accent : UiTheme.Border;
        }

        // ------------------------------------------------------------------ lists

        private void NavigateLocal(string Path)
        {
            _localPath = (Path ?? "").Trim();
            if (_localPath.Length > 0)
            {
                try { _localPath = System.IO.Path.GetFullPath(_localPath); } catch { }
            }
            _updating = true;
            try { ReloadLocal(); } finally { _updating = false; }
        }

        private bool ReloadLocal()
        {
            var Res = W.ListLocal(_localPath);
            if (!Res.Success && !String.IsNullOrEmpty(_localPath))
            {
                // The directory may have disappeared: fall back to its parent or the home folder.
                var Parent = W.GetLocalParent(_localPath);
                Res = W.ListLocal(Parent);
                if (Res.Success) _localPath = Parent;
                else if (!String.IsNullOrEmpty(SafeUserHome()))
                {
                    _localPath = SafeUserHome();
                    Res = W.ListLocal(_localPath);
                }
            }

            _localEntries = Res.Success ? Res.Value.ToList() : new List<LocalEntry>();
            var Rows = new List<LocalEntry>();
            if (!String.IsNullOrEmpty(_localPath))
            {
                var Parent = W.GetLocalParent(_localPath);
                Rows.Add(new LocalEntry { Name = "..", FullPath = Parent, IsDirectory = true, IsParent = true });
            }
            Rows.AddRange(_localEntries);

            _localPathBox.Text = _localPath;
            _localList.ItemsSource = Rows.Select(BuildLocalRow).ToList();
            return Res.Success;
        }

        private bool ReloadImage()
        {
            var Res = W.ListImageFs(_imagePath);
            if (!Res.Success)
            {
                _imageEntries = new List<FsEntry>();
                _imageList.ItemsSource = null;
                return false;
            }

            _imageEntries = Res.Value.ToList();
            var Rows = new List<FsEntry>();
            if (_imagePath != "/")
            {
                Rows.Add(new FsEntry
                {
                    Name = "..",
                    FullPath = ImageWorkspace.GetParentFsPath(_imagePath),
                    IsDirectory = true,
                    IsParent = true,
                    Type = "Parent"
                });
            }
            Rows.AddRange(_imageEntries);
            _imagePathText.Text = _imagePath;
            _imageList.ItemsSource = Rows.Select(BuildImageRow).ToList();
            return true;
        }

        private ListBoxItem BuildLocalRow(LocalEntry Entry)
        {
            // Content is not hit-testable so the pointer always hits the ListBoxItem; the item
            // itself accepts drops, otherwise dropping onto a populated list (no empty area)
            // is not delivered to the panel handlers below.
            var Grid = new Grid { ColumnDefinitions = new ColumnDefinitions("44,*,96,140"), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            var Badge = UiTheme.Badge(Entry.IsParent ? ".." : Entry.IsDrive ? "DRV" : Entry.IsDirectory ? "DIR" : "FILE",
                new SolidColorBrush(Color.Parse("#2B3648")), Entry.IsDirectory ? UiTheme.Cyan : UiTheme.Muted);
            Badge.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetColumn(Badge, 0);
            Grid.Children.Add(Badge);

            var Name = UiTheme.Text(Entry.IsParent ? ".. (наверх)" : Entry.Name, 13, Entry.IsDirectory ? UiTheme.TextBrush : UiTheme.TextBrush, Entry.IsDirectory);
            Name.Margin = new Thickness(6, 0, 4, 0);
            Name.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(Name, 1);
            Grid.Children.Add(Name);

            var Size = Entry.IsDirectory ? "<DIR>" : UiTheme.FormatSize(Entry.Size);
            var SizeBlock = UiTheme.MutedText(Size, 12);
            SizeBlock.HorizontalAlignment = HorizontalAlignment.Right;
            SizeBlock.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(SizeBlock, 2);
            Grid.Children.Add(SizeBlock);

            var Date = Entry.IsParent || Entry.Modified == default ? "" : Entry.Modified.ToString("yyyy-MM-dd HH:mm");
            var DateBlock = UiTheme.MutedText(Date, 11);
            DateBlock.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(DateBlock, 3);
            Grid.Children.Add(DateBlock);

            var Item = new ListBoxItem
            {
                Content = Grid,
                Tag = Entry,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 5)
            };
            DragDrop.SetAllowDrop(Item, true);
            return Item;
        }

        private ListBoxItem BuildImageRow(FsEntry Entry)
        {
            var Grid = new Grid { ColumnDefinitions = new ColumnDefinitions("50,*,96,70"), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            var BadgeText = Entry.IsParent ? ".." : Entry.IsDirectory ? "DIR" : Entry.IsSymLink ? "LNK" : Entry.Type == "File" ? "FILE" : Entry.Type.ToUpperInvariant();
            var BadgeBg = Entry.IsSymLink ? new SolidColorBrush(Color.Parse("#3B2F5C")) : new SolidColorBrush(Color.Parse("#233247"));
            var BadgeFg = Entry.IsSymLink ? UiTheme.Purple : Entry.IsDirectory ? UiTheme.Cyan : UiTheme.Muted;
            var Badge = UiTheme.Badge(BadgeText, BadgeBg, BadgeFg);
            Badge.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetColumn(Badge, 0);
            Grid.Children.Add(Badge);

            var DisplayName = Entry.IsParent ? ".. (наверх)" : Entry.Name;
            if (!Entry.IsParent && Entry.IsSymLink && !String.IsNullOrEmpty(Entry.Target))
                DisplayName += "  →  " + Entry.Target;
            var Name = UiTheme.Text(DisplayName, 13, UiTheme.TextBrush, Entry.IsDirectory);
            Name.Margin = new Thickness(6, 0, 4, 0);
            Name.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(Name, 1);
            Grid.Children.Add(Name);

            var Size = (Entry.IsDirectory || Entry.IsParent) ? "<DIR>" : UiTheme.FormatSize(Entry.Size);
            var SizeBlock = UiTheme.MutedText(Size, 12);
            SizeBlock.HorizontalAlignment = HorizontalAlignment.Right;
            SizeBlock.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(SizeBlock, 2);
            Grid.Children.Add(SizeBlock);

            var ModeBlock = UiTheme.MutedText(Entry.IsParent ? "" : Entry.ModeText, 11, false);
            ModeBlock.FontFamily = UiTheme.MonoFont;
            ModeBlock.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(ModeBlock, 3);
            Grid.Children.Add(ModeBlock);

            var Item = new ListBoxItem
            {
                Content = Grid,
                Tag = Entry,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 5)
            };
            DragDrop.SetAllowDrop(Item, true);
            return Item;
        }

        private List<LocalEntry> SelectedLocal(bool IncludeParent = false) =>
            (_localList.SelectedItems ?? new List<object>()).OfType<ListBoxItem>()
            .Select(I => I.Tag as LocalEntry).Where(E => E != null && (IncludeParent || !E.IsParent)).ToList();

        private List<FsEntry> SelectedImage(bool IncludeParent = false) =>
            (_imageList.SelectedItems ?? new List<object>()).OfType<ListBoxItem>()
            .Select(I => I.Tag as FsEntry).Where(E => E != null && (IncludeParent || !E.IsParent)).ToList();

        private object FirstSelected(Side side)
        {
            var Lists = side == Side.Local ? SelectedLocal(true).Cast<object>() : SelectedImage(true).Cast<object>();
            return Lists.FirstOrDefault();
        }

        // ------------------------------------------------------------------ navigation / actions

        private async Task EnterSelectedAsync(Side Side)
        {
            if (!W.HasOpenedFilesystem && Side == Side.Image) return;
            if (Side == Side.Local)
            {
                var Selected = SelectedLocal(true).FirstOrDefault();
                if (Selected == null) return;
                if (Selected.IsDirectory)
                    NavigateLocal(Selected.FullPath);
            }
            else
            {
                var Selected = SelectedImage(true).FirstOrDefault();
                if (Selected == null) return;
                if (Selected.IsDirectory)
                {
                    _imagePath = ImageWorkspace.NormalizeFsPath(Selected.FullPath);
                    _updating = true;
                    try { ReloadImage(); } finally { _updating = false; }
                }
            }
        }

        private async void OnRootKeyDown(object Sender, KeyEventArgs E)
        {
            if (E.Handled) return;
            if (_host.IsBusy) return;
            if ((_localPathBox != null) && _localPathBox.IsFocused)
                return;
            if (E.Key == Key.Tab)
            {
                SetActive(_active == Side.Local ? Side.Image : Side.Local);
                if (_active == Side.Local) _localList.Focus(); else if (_imageList.IsEnabled) _imageList.Focus();
                E.Handled = true;
            }
            else if (E.Key == Key.Enter)
            {
                await EnterSelectedAsync(_active);
                E.Handled = true;
            }
        }

        internal async Task ExecuteActionAsync(string Id)
        {
            if (!W.HasOpenedFilesystem)
            {
                _host.SetStatus("Сначала откройте ФС: выберите узел ФС в дереве и нажмите F4", true, false);
                return;
            }

            switch (Id)
            {
                case WorkspaceActionIds.FsRefresh:
                    RefreshFromWorkspace();
                    _host.SetStatus("Списки файлов обновлены", false, true);
                    return;
                case WorkspaceActionIds.FsUp:
                    await GoUpAsync();
                    return;
                case WorkspaceActionIds.FsProperties:
                    await OpenPropertiesAsync();
                    return;
                case WorkspaceActionIds.FsCopy:
                    await CopyAsync();
                    return;
                case WorkspaceActionIds.FsMkdir:
                    await MkdirAsync();
                    return;
                case WorkspaceActionIds.FsRename:
                    await RenameAsync();
                    return;
                case WorkspaceActionIds.FsDelete:
                    await DeleteAsync();
                    return;
            }
        }

        private async Task GoUpAsync()
        {
            _updating = true;
            try
            {
                if (_active == Side.Local)
                {
                    _localPath = W.GetLocalParent(_localPath);
                    ReloadLocal();
                }
                else
                {
                    if (_imagePath != "/")
                    {
                        _imagePath = ImageWorkspace.GetParentFsPath(_imagePath);
                        ReloadImage();
                    }
                }
            }
            finally
            {
                _updating = false;
            }
        }

        private async Task OpenPropertiesAsync()
        {
            var Entry = SelectedImage().FirstOrDefault();
            if (Entry == null)
            {
                _host.SetStatus("Выберите файл, каталог или ссылку в панели образа, затем нажмите «Свойства…» (Alt+Enter)", true, false);
                return;
            }

            var Path = Entry.FullPath;
            var Res = await _host.RunWorkspaceAsync<FsItemProperties>("Чтение свойств файла…",
                () => W.GetFsItemProperties(Path), false);
            if (!Res.Success) return;

            var Dialog = new FsPropertiesDialog(_host, Path, Res.Value);
            await Dialog.ShowDialog(_host);
        }

        private async Task CopyAsync()
        {
            if (_active == Side.Local)
            {
                var Entries = SelectedLocal();
                if (Entries.Count == 0)
                {
                    _host.SetStatus("Выберите файлы или папки в локальной панели (F5 копирует в текущий каталог ФС)", true, false);
                    return;
                }
                await CopyLocalPathsToImageAsync(Entries.Select(E => E.FullPath).ToList());
            }
            else
            {
                var Entries = SelectedImage();
                if (Entries.Count == 0)
                {
                    _host.SetStatus("Выберите файлы или папки в панели образа (F5 копирует в текущий локальный каталог)", true, false);
                    return;
                }
                if (String.IsNullOrEmpty(_localPath))
                {
                    _host.SetStatus("Сначала откройте каталог на локальной панели", true, false);
                    return;
                }
                await CopyImagePathsToLocalAsync(Entries.Select(E => E.FullPath).ToList(), _localPath);
            }
        }

        private async Task CopyLocalPathsToImageAsync(List<string> LocalPaths)
        {
            var Dest = _imagePath;
            await _host.RunWorkspaceAsync("Копирование в образ…", () => Aggregate(LocalPaths.Select(Path => (Func<OperationResult>)(() => W.ImportLocalToImageFs(Path, Dest))), "Скопировано в образ"));
        }

        private async Task CopyImagePathsToLocalAsync(List<string> FsPaths, string DestDir)
        {
            await _host.RunWorkspaceAsync("Экспорт из образа…", () => Aggregate(FsPaths.Select(Path => (Func<OperationResult>)(() => W.ExportImageFsItem(Path, DestDir))), "Экспортировано из образа"));
        }

        private static OperationResult Aggregate(IEnumerable<Func<OperationResult>> Actions, string Verb)
        {
            int OkCount = 0;
            var Errors = new List<string>();
            foreach (var Action in Actions)
            {
                var Res = Action();
                if (Res.Success) OkCount++;
                else Errors.Add(Res.Error);
            }
            if (Errors.Count == 0)
                return OperationResult.Ok($"{Verb}: {OkCount}");
            if (OkCount > 0)
                return OperationResult.Ok($"{Verb}: {OkCount}, ошибок: {Errors.Count} ({String.Join("; ", Errors.Take(3))})");
            return OperationResult.Fail(String.Join("; ", Errors.Take(4)));
        }

        private async Task MkdirAsync()
        {
            if (_active == Side.Local && String.IsNullOrEmpty(_localPath))
            {
                _host.SetStatus("Сначала выберите диск или каталог на локальной панели", true, false);
                return;
            }
            var Name = await Dialogs.PromptAsync(_host, "Создать папку",
                _active == Side.Local ? $"Новая папка в {_localPath}" : $"Новая папка в ФС {_imagePath}", "");
            if (Name == null) return;

            if (_active == Side.Local)
            {
                var Dir = _localPath;
                await _host.RunWorkspaceAsync("Создание папки…", () => W.CreateLocalDirectory(Dir, Name));
            }
            else
            {
                var Dir = _imagePath;
                await _host.RunWorkspaceAsync("Создание папки в образе…", () => W.CreateImageFsDirectory(Dir, Name));
            }
        }

        private async Task RenameAsync()
        {
            var IsLocal = _active == Side.Local;
            if (IsLocal)
            {
                var Entry = SelectedLocal().FirstOrDefault();
                if (Entry == null) { _host.SetStatus("Выберите один элемент для переименования", true, false); return; }
                if (SelectedLocal().Count > 1) { _host.SetStatus("Переименование поддерживает только один элемент", true, false); return; }
                var NewName = await Dialogs.PromptAsync(_host, "Переименовать", $"{Entry.Name} →", Entry.Name);
                if (NewName == null || NewName == Entry.Name) return;
                var Full = Entry.FullPath;
                await _host.RunWorkspaceAsync("Переименование…", () => W.RenameLocalEntry(Full, NewName));
            }
            else
            {
                var Selected = SelectedImage();
                if (Selected.Count != 1) { _host.SetStatus("Выберите один элемент для переименования", true, false); return; }
                var Entry = Selected[0];
                var NewName = await Dialogs.PromptAsync(_host, "Переименовать в образе", $"{Entry.Name} →", Entry.Name);
                if (NewName == null || NewName == Entry.Name) return;
                var Full = Entry.FullPath;
                await _host.RunWorkspaceAsync("Переименование в образе…", () => W.RenameImageFsItem(Full, NewName));
            }
        }

        private async Task DeleteAsync()
        {
            var IsLocal = _active == Side.Local;
            if (IsLocal)
            {
                var Entries = SelectedLocal();
                if (Entries.Count == 0) { _host.SetStatus("Выберите элементы для удаления", true, false); return; }
                var Names = String.Join("\n", Entries.Take(8).Select(E => "• " + E.Name)) + (Entries.Count > 8 ? $"\n… и ещё {Entries.Count - 8}" : "");
                var Ok = await Dialogs.ConfirmAsync(_host, "Удалить локальные файлы", $"Удалить безвозвратно ({Entries.Count}):\n{Names}", "Удалить");
                if (!Ok) return;
                await _host.RunWorkspaceAsync("Удаление…", () => Aggregate(Entries.Select(E => (Func<OperationResult>)(() => W.DeleteLocalEntry(E.FullPath))), "Удалено"));
            }
            else
            {
                var Entries = SelectedImage();
                if (Entries.Count == 0) { _host.SetStatus("Выберите элементы для удаления", true, false); return; }
                var Names = String.Join("\n", Entries.Take(8).Select(E => "• " + E.Name)) + (Entries.Count > 8 ? $"\n… и ещё {Entries.Count - 8}" : "");
                var Ok = await Dialogs.ConfirmAsync(_host, "Удалить из образа",
                    $"Удалить из файловой системы образа ({Entries.Count})?\n{Names}\n\nИзменение попадёт в файл после сохранения (Ctrl+S).", "Удалить");
                if (!Ok) return;
                await _host.RunWorkspaceAsync("Удаление из образа…", () => Aggregate(Entries.Select(E => (Func<OperationResult>)(() => W.DeleteImageFsItem(E.FullPath))), "Удалено из образа"));
            }
        }

        // ------------------------------------------------------------------ drag & drop

        private Side SideOf(object Sender)
        {
            if (ReferenceEquals(Sender, _imagePanel) || ReferenceEquals(Sender, _imageList))
                return Side.Image;
            return Side.Local;
        }

        private void OnListPointerPressed(object Sender, PointerPressedEventArgs E)
        {
            SetActive(Sender == _localList ? Side.Local : Side.Image);
            if (E.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _dragStart = E.GetPosition(this);
                _dragArmed = true;
                _dragSide = Sender == _localList ? Side.Local : Side.Image;
            }
            else
            {
                _dragArmed = false;
            }
        }

        private void OnListPointerReleased(object Sender, PointerReleasedEventArgs E)
        {
            _dragArmed = false;
        }

        private async void OnListPointerMoved(object Sender, PointerEventArgs E)
        {
            if (!_dragArmed) return;
            if (!E.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _dragArmed = false;
                return;
            }
            var Pos = E.GetPosition(this);
            if ((Math.Abs(Pos.X - _dragStart.X) < 8) && (Math.Abs(Pos.Y - _dragStart.Y) < 8))
                return;

            _dragArmed = false;
            var DragSide = _dragSide;
            List<string> Paths;
            if (DragSide == Side.Local)
            {
                if (String.IsNullOrEmpty(_localPath) || !W.HasOpenedFilesystem) return;
                Paths = SelectedLocal().Select(E => E.FullPath).ToList();
            }
            else
            {
                if (!W.HasOpenedFilesystem) return;
                if (String.IsNullOrEmpty(_localPath)) return;
                Paths = SelectedImage().Select(E => E.FullPath).ToList();
            }
            if (Paths.Count == 0) return;

            _dragPayload = (DragSide, Paths);
            var Data = new DataObject();
            Data.Set(DataFormats.Text, "nyaimagetool-fs-item");
            try
            {
                await DragDrop.DoDragDrop(E, Data, DragDropEffects.Copy);
            }
            catch
            {
                // Ignore platform drag failures; shortcuts/menu remain available.
            }
            finally
            {
                _dragPayload = null;
            }
        }

        private bool CanAcceptDrop(object Sender, IDataObject Data)
        {
            var Target = SideOf(Sender);
            if (Target == Side.Image)
            {
                if (!W.HasOpenedFilesystem) return false;
                if (_dragPayload != null) return _dragPayload.Value.Side == Side.Local;
                return (Data != null) && Data.Contains(DataFormats.Files);
            }
            else
            {
                if (_dragPayload != null) return (_dragPayload.Value.Side == Side.Image) && !String.IsNullOrEmpty(_localPath);
                return false;
            }
        }

        private void OnPanelDragOver(object Sender, DragEventArgs E)
        {
            if (E.Handled) return;
            E.DragEffects = CanAcceptDrop(Sender, E.Data) ? DragDropEffects.Copy : DragDropEffects.None;
            E.Handled = true;
        }

        private async void OnPanelDrop(object Sender, DragEventArgs E)
        {
            if (E.Handled) return;
            var Target = SideOf(Sender);

            if (Target == Side.Image)
            {
                if (!W.HasOpenedFilesystem)
                {
                    _host.SetStatus("Сначала откройте ФС (узел ФС → F4), затем перетаскивайте файлы в панель образа", true, false);
                    E.Handled = true;
                    return;
                }
                if (_dragPayload != null && _dragPayload.Value.Side == Side.Local)
                {
                    e_Handled(E);
                    await CopyLocalPathsToImageAsync(_dragPayload.Value.Paths);
                    return;
                }
                var Files = E.Data.GetFiles();
                if (Files != null)
                {
                    var Paths = Files.Select(F => F.TryGetLocalPath() ?? F.Path?.LocalPath)
                        .Where(P => !String.IsNullOrEmpty(P) && (File.Exists(P) || Directory.Exists(P))).ToList();
                    if (Paths.Count > 0)
                    {
                        e_Handled(E);
                        await CopyLocalPathsToImageAsync(Paths);
                    }
                }
            }
            else
            {
                if (_dragPayload != null && _dragPayload.Value.Side == Side.Image)
                {
                    if (String.IsNullOrEmpty(_localPath))
                    {
                        _host.SetStatus("Сначала откройте каталог на локальной панели", true, false);
                        e_Handled(E);
                        return;
                    }
                    e_Handled(E);
                    await CopyImagePathsToLocalAsync(_dragPayload.Value.Paths, _localPath);
                }
            }
        }

        private static void e_Handled(DragEventArgs E) => E.Handled = true;
    }
}
