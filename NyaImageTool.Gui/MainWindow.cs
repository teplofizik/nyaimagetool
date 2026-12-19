using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using NyaImageTool.Gui.Views;
using NyaImageTool.Ui.Core;
using NyaImageTool.Ui.Core.Actions;
using NyaImageTool.Ui.Core.Models;

namespace NyaImageTool.Gui
{
    public sealed class MainWindow : Window
    {
        internal ImageWorkspace Workspace { get; }

        private readonly string _initialPath;
        private Grid _rootGrid;
        private Grid _contentGrid;
        private Menu _menu;
        private Border _toolbarPanel;
        private TreeView _tree;
        private ComboBox _formatCombo;
        private TextBlock _imageTitle;
        private TextBlock _imageSubtitle;
        private Border _dirtyBadge;
        private TabControl _tabs;
        private TabItem _tabOverview;
        private TabItem _tabFs;
        private TabItem _tabDtb;
        private TabItem _tabKernel;
        private TabItem _tabServices;
        private StackPanel _overviewPanel;
        private TextBlock _statusText;
        private ProgressBar _busyBar;

        private FsEditorView _fsView;
        private DtbEditorView _dtbView;
        private KernelView _kernelView;
        private ServicesView _servicesView;

        private readonly Dictionary<string, MenuItem> _menuByAction = new Dictionary<string, MenuItem>();
        private readonly Dictionary<string, Button> _toolbarByAction = new Dictionary<string, Button>();

        private bool _busy;
        private bool _updating;
        private string _lastTreeImage = "";

        public MainWindow(string initialPath = null)
        {
            _initialPath = initialPath;
            Workspace = new ImageWorkspace();

            Title = "NyaImageTool — образы и файлы прошивок";
            Width = 1480;
            Height = 920;
            MinWidth = 1120;
            MinHeight = 720;
            Background = UiTheme.Bg;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            Content = BuildRoot();

            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, OnWindowDragOver);
            AddHandler(DragDrop.DropEvent, OnWindowDrop);
            AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

            Opened += async (_, _) =>
            {
                RefreshAll();
                if (!String.IsNullOrWhiteSpace(_initialPath) && File.Exists(_initialPath))
                    await OpenImageAsync(_initialPath, null);
            };
            Closed += (_, _) =>
            {
                try { Workspace.Dispose(); } catch { }
            };
        }

        // ------------------------------------------------------------------ layout construction

        private Control BuildRoot()
        {
            _rootGrid = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
                Background = UiTheme.Bg
            };

            _menu = BuildMenu();
            Grid.SetRow(_menu, 0);
            _rootGrid.Children.Add(_menu);

            _toolbarPanel = BuildToolbar();
            Grid.SetRow(_toolbarPanel, 1);
            _rootGrid.Children.Add(_toolbarPanel);

            _contentGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("370,*"),
                Margin = new Thickness(12, 10, 12, 10)
            };
            var Left = BuildLeftPanel();
            Grid.SetColumn(Left, 0);
            _contentGrid.Children.Add(Left);

            var Right = BuildRightTabs();
            Grid.SetColumn(Right, 1);
            Right.Margin = new Thickness(12, 0, 0, 0);
            _contentGrid.Children.Add(Right);

            Grid.SetRow(_contentGrid, 2);
            _rootGrid.Children.Add(_contentGrid);

            var StatusArea = BuildStatusBar();
            Grid.SetRow(StatusArea, 3);
            _rootGrid.Children.Add(StatusArea);

            return _rootGrid;
        }

        private Menu BuildMenu()
        {
            var Menu = new Menu { Background = UiTheme.Panel, Foreground = UiTheme.TextBrush };
            MenuItem Top(string Header) => new MenuItem { Header = Header };

            void AddAction(MenuItem Parent, string Id)
            {
                var Action = WorkspaceActions.Find(Id);
                if (Action == null) return;
                var Item = new MenuItem
                {
                    Header = String.IsNullOrEmpty(Action.Gesture) ? Action.Title : $"{Action.Title}    {Action.Gesture}"
                };
                ToolTip.SetTip(Item, Action.Description);
                Item.Click += async (_, _) => await ExecuteActionAsync(Id);
                Parent.Items.Add(Item);
                _menuByAction[Id] = Item;
            }

            var File = Top("Файл");
            AddAction(File, WorkspaceActionIds.ImageOpen);
            AddAction(File, WorkspaceActionIds.ImageSave);
            AddAction(File, WorkspaceActionIds.ImageSaveAs);
            AddAction(File, WorkspaceActionIds.ImageRefresh);
            File.Items.Add(new Separator());
            AddAction(File, WorkspaceActionIds.ImageClose);
            File.Items.Add(new Separator());
            var Exit = new MenuItem { Header = "Выход" };
            Exit.Click += (_, _) => Close();
            File.Items.Add(Exit);
            Menu.Items.Add(File);

            var Node = Top("Узел");
            AddAction(Node, WorkspaceActionIds.NodeOpen);
            AddAction(Node, WorkspaceActionIds.NodeExportRaw);
            AddAction(Node, WorkspaceActionIds.NodeReplace);
            Node.Items.Add(new Separator());
            AddAction(Node, WorkspaceActionIds.NodeDrop);
            Menu.Items.Add(Node);

            var Fs = Top("ФС редактор");
            AddAction(Fs, WorkspaceActionIds.FsOpenEditor);
            Fs.Items.Add(new Separator());
            AddAction(Fs, WorkspaceActionIds.FsProperties);
            Fs.Items.Add(new Separator());
            AddAction(Fs, WorkspaceActionIds.FsCopy);
            AddAction(Fs, WorkspaceActionIds.FsMkdir);
            AddAction(Fs, WorkspaceActionIds.FsRename);
            AddAction(Fs, WorkspaceActionIds.FsDelete);
            Fs.Items.Add(new Separator());
            AddAction(Fs, WorkspaceActionIds.FsUp);
            AddAction(Fs, WorkspaceActionIds.FsRefresh);
            Menu.Items.Add(Fs);

            var Dtb = Top("Device Tree");
            AddAction(Dtb, WorkspaceActionIds.DtbSetProperty);
            AddAction(Dtb, WorkspaceActionIds.DtbAddProperty);
            AddAction(Dtb, WorkspaceActionIds.DtbDeleteProperty);
            Dtb.Items.Add(new Separator());
            AddAction(Dtb, WorkspaceActionIds.DtbAddNode);
            AddAction(Dtb, WorkspaceActionIds.DtbDeleteNode);
            Dtb.Items.Add(new Separator());
            AddAction(Dtb, WorkspaceActionIds.DtbRefresh);
            Menu.Items.Add(Dtb);

            var Services = Top("Сервисы");
            AddAction(Services, WorkspaceActionIds.ServiceStart);
            AddAction(Services, WorkspaceActionIds.ServiceStop);
            AddAction(Services, WorkspaceActionIds.ServiceRefresh);
            Menu.Items.Add(Services);

            return Menu;
        }

        private Border BuildToolbar()
        {
            var Panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(12, 8, 12, 6)
            };

            void AddToolbarButton(string Id, bool Primary = false, string CustomText = null)
            {
                var Action = WorkspaceActions.Find(Id);
                if (Action == null) return;
                var Text = CustomText ?? Action.Title.Replace("…", "");
                var Btn = UiTheme.Button(Text, Primary, Action.Description + (String.IsNullOrEmpty(Action.Gesture) ? "" : $"  ({Action.Gesture})"));
                Btn.Click += async (_, _) => await ExecuteActionAsync(Id);
                _toolbarByAction[Id] = Btn;
                Panel.Children.Add(Btn);
            }

            AddToolbarButton(WorkspaceActionIds.ImageOpen, true);
            AddToolbarButton(WorkspaceActionIds.ImageSave);
            AddToolbarButton(WorkspaceActionIds.ImageSaveAs);
            Panel.Children.Add(new Border { Width = 1, Background = UiTheme.Border, Margin = new Thickness(4, 2) });
            AddToolbarButton(WorkspaceActionIds.NodeOpen, false, "Открыть узел");
            AddToolbarButton(WorkspaceActionIds.NodeExportRaw, false, "Экспорт");
            AddToolbarButton(WorkspaceActionIds.NodeReplace, false, "Заменить");
            AddToolbarButton(WorkspaceActionIds.NodeDrop, false, "Удалить узел");

            return new Border
            {
                Background = UiTheme.Panel,
                BorderBrush = UiTheme.Border,
                BorderThickness = new Thickness(0, 1, 0, 1),
                Child = Panel
            };
        }

        private Control BuildLeftPanel()
        {
            var Layout = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,Auto,*"),
                Margin = new Thickness(0)
            };

            var Header = new StackPanel { Spacing = 4 };
            var HeadRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            HeadRow.Children.Add(UiTheme.Text("ОБРАЗ", 11, UiTheme.Accent, true));
            _dirtyBadge = UiTheme.Badge("ИЗМЕНЁН", new SolidColorBrush(Color.Parse("#5A3D10")), UiTheme.Orange);
            _dirtyBadge.IsVisible = false;
            HeadRow.Children.Add(_dirtyBadge);
            Header.Children.Add(HeadRow);

            _imageTitle = UiTheme.Text("Образ не открыт", 15, UiTheme.TextBrush, true);
            _imageTitle.Margin = new Thickness(0, 2, 0, 0);
            Header.Children.Add(_imageTitle);
            _imageSubtitle = UiTheme.MutedText("Перетащите файл образа в окно или нажмите «Открыть образ…»", 11, true);
            Header.Children.Add(_imageSubtitle);

            var FormatRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                Margin = new Thickness(0, 10, 0, 0)
            };
            var FormatLabel = UiTheme.MutedText("Формат при открытии:", 11);
            FormatLabel.VerticalAlignment = VerticalAlignment.Center;
            FormatLabel.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(FormatLabel, 0);
            FormatRow.Children.Add(FormatLabel);

            _formatCombo = new ComboBox
            {
                ItemsSource = Workspace.GetFormatOptions(),
                SelectedIndex = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                FontSize = 12,
                MinHeight = 30
            };
            ToolTip.SetTip(_formatCombo, "Автоопределение или принудительный формат (контейнер, ФС, ядро, DTB)");
            Grid.SetColumn(_formatCombo, 1);
            FormatRow.Children.Add(_formatCombo);
            Header.Children.Add(FormatRow);

            Grid.SetRow(Header, 0);
            Layout.Children.Add(Header);

            var TreeCard = new Border
            {
                Background = UiTheme.Card,
                BorderBrush = UiTheme.Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(4),
                Margin = new Thickness(0, 10, 0, 0)
            };
            _tree = new TreeView
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(2),
                SelectionMode = SelectionMode.Single
            };
            _tree.SelectionChanged += OnTreeSelectionChanged;
            _tree.DoubleTapped += OnTreeDoubleTapped;
            TreeCard.Child = _tree;
            Grid.SetRow(TreeCard, 1);
            Layout.Children.Add(TreeCard);

            var Hint = UiTheme.MutedText("Двойной клик по узлу ФС / ядру / DTB открывает его редактор.\nПеретащите файл образа в окно, чтобы открыть его.", 11, true);
            Hint.Margin = new Thickness(2, 8, 0, 0);
            Grid.SetRow(Hint, 2);
            Layout.Children.Add(Hint);

            // Rows: header auto, tree fills remaining; hint placed under tree using a 3-row wrapper.
            var Wrapper = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
            Grid.SetRow(Header, 0);
            Grid.SetRow(TreeCard, 1);
            Grid.SetRow(Hint, 2);
            Layout.Children.Remove(Header);
            Layout.Children.Remove(TreeCard);
            Layout.Children.Remove(Hint);
            Wrapper.Children.Add(Header);
            Wrapper.Children.Add(TreeCard);
            Wrapper.Children.Add(Hint);
            return Wrapper;
        }

        private Control BuildRightTabs()
        {
            _tabs = new TabControl
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(0),
                Margin = new Thickness(0)
            };

            _overviewPanel = new StackPanel { Spacing = 12 };
            var OverviewScroll = new ScrollViewer
            {
                Content = _overviewPanel,
                Padding = new Thickness(4, 10, 12, 12)
            };
            _tabOverview = new TabItem { Header = "Обзор", Content = OverviewScroll };

            _fsView = new FsEditorView(this);
            _tabFs = new TabItem { Header = "ФС редактор", Content = _fsView };

            _dtbView = new DtbEditorView(this);
            _tabDtb = new TabItem { Header = "Device Tree", Content = _dtbView };

            _kernelView = new KernelView(this);
            _tabKernel = new TabItem { Header = "Ядро", Content = _kernelView };

            _servicesView = new ServicesView(this);
            _tabServices = new TabItem { Header = "Сервисы (SFTP / NFS / TFTP)", Content = _servicesView };

            _tabs.Items.Add(_tabOverview);
            _tabs.Items.Add(_tabFs);
            _tabs.Items.Add(_tabDtb);
            _tabs.Items.Add(_tabKernel);
            _tabs.Items.Add(_tabServices);
            _tabs.SelectedItem = _tabOverview;
            return _tabs;
        }

        private Control BuildStatusBar()
        {
            var GridBar = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Background = UiTheme.Panel,
                Margin = new Thickness(0)
            };

            var BorderTop = new Border
            {
                Background = UiTheme.Panel,
                BorderBrush = UiTheme.Border,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = GridBar
            };

            _statusText = UiTheme.Text("Готово", 12, UiTheme.Muted);
            _statusText.Margin = new Thickness(12, 7, 12, 7);
            _statusText.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(_statusText, 0);
            GridBar.Children.Add(_statusText);

            _busyBar = new ProgressBar
            {
                IsIndeterminate = true,
                Width = 150,
                Height = 4,
                IsVisible = false,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_busyBar, 1);
            GridBar.Children.Add(_busyBar);

            return BorderTop;
        }

        // ------------------------------------------------------------------ busy / status / refresh

        internal void SetStatus(string Text, bool Error = false, bool Success = true)
        {
            if (_statusText == null) return;
            _statusText.Text = Text ?? "";
            _statusText.Foreground = Error ? UiTheme.Red : (Success ? UiTheme.Green : UiTheme.Muted);
            ToolTip.SetTip(_statusText, _statusText.Text);
        }

        private void ApplyResult(OperationResult Res, string Context = null)
        {
            if (Res == null) return;
            if (Res.Success)
                SetStatus(String.IsNullOrEmpty(Context) ? Res.Message : $"{Context}: {Res.Message}", false, true);
            else
                SetStatus($"Ошибка{(String.IsNullOrEmpty(Context) ? "" : " (" + Context + ")")}: {Res.Error}", true, false);
        }

        private void SetBusy(bool Busy, string Text = null)
        {
            _busy = Busy;
            if (_busyBar != null) _busyBar.IsVisible = Busy;
            if (_contentGrid != null) _contentGrid.IsEnabled = !Busy;
            if (_toolbarPanel != null) _toolbarPanel.IsEnabled = !Busy;
            if (_menu != null) _menu.IsEnabled = !Busy;
            if (Busy && _statusText != null)
            {
                _statusText.Text = String.IsNullOrEmpty(Text) ? "Выполняется…" : Text;
                _statusText.Foreground = UiTheme.Muted;
            }
            if (!Busy)
                UpdateActions();
        }

        internal async Task<OperationResult> RunWorkspaceAsync(string BusyText, Func<OperationResult> Work, bool Refresh = true)
        {
            if (_busy) return OperationResult.Fail("Дождитесь завершения текущей операции");
            SetBusy(true, BusyText);
            OperationResult Res;
            try
            {
                Res = await Task.Run(Work);
            }
            catch (Exception E)
            {
                Res = OperationResult.Fail(E.Message);
            }
            SetBusy(false);
            if (Refresh) RefreshAll();
            ApplyResult(Res);
            return Res;
        }

        internal async Task<OperationResult<T>> RunWorkspaceAsync<T>(string BusyText, Func<OperationResult<T>> Work, bool Refresh = true)
        {
            if (_busy) return OperationResult<T>.Fail("Дождитесь завершения текущей операции");
            SetBusy(true, BusyText);
            OperationResult<T> Res;
            try
            {
                Res = await Task.Run(Work);
            }
            catch (Exception E)
            {
                Res = OperationResult<T>.Fail(E.Message);
            }
            SetBusy(false);
            if (Refresh) RefreshAll();
            ApplyResult(Res);
            return Res;
        }

        internal void RefreshAll()
        {
            if (_updating) return;
            _updating = true;
            try
            {
                if (!Workspace.HasImage)
                {
                    _fsView.OnImageChanged();
                    _dtbView.Clear();
                    _kernelView.Clear();
                }

                RefreshTree();
                UpdateHeader();
                UpdateActions();

                _tabFs.IsEnabled = Workspace.HasOpenedFilesystem;
                _tabDtb.IsEnabled = Workspace.HasOpenedDevtree;
                _tabKernel.IsEnabled = _kernelView.HasInfo;
                if ((_tabs.SelectedItem == _tabFs) && !_tabFs.IsEnabled) _tabs.SelectedItem = _tabOverview;
                if ((_tabs.SelectedItem == _tabDtb) && !_tabDtb.IsEnabled) _tabs.SelectedItem = _tabOverview;
                if ((_tabs.SelectedItem == _tabKernel) && !_tabKernel.IsEnabled) _tabs.SelectedItem = _tabOverview;

                _fsView.RefreshFromWorkspace();
                _dtbView.RefreshFromWorkspace();
                _kernelView.RefreshFromWorkspace();
                _servicesView.RefreshFromWorkspace();
                RefreshOverview();
            }
            finally
            {
                _updating = false;
            }
        }

        private void UpdateHeader()
        {
            if (!Workspace.HasImage)
            {
                _imageTitle.Text = "Образ не открыт";
                _imageSubtitle.Text = "Перетащите файл образа в окно или нажмите «Открыть образ…»";
                _dirtyBadge.IsVisible = false;
                return;
            }

            var Root = Workspace.Tree.FirstOrDefault();
            _imageTitle.Text = Path.GetFileName(Workspace.ImagePath);
            var Format = Root?.Format;
            if (String.IsNullOrEmpty(Format) && Root != null)
                Format = Root.Category.ToString();
            var Nodes = CountItems(Workspace.Tree);
            _imageSubtitle.Text = $"{Format ?? "?"} · узлов: {Nodes} · {UiTheme.FormatSize(Root?.Size ?? 0)}" +
                (Workspace.IsLargeReadOnly ? " · только чтение" : "") + Environment.NewLine + Workspace.ImagePath;
            _imageSubtitle.TextWrapping = TextWrapping.Wrap;
            _imageSubtitle.TextTrimming = TextTrimming.None;
            _dirtyBadge.IsVisible = Workspace.IsDirty;
        }

        private static int CountItems(IEnumerable<ImageTreeItem> Items)
        {
            int N = 0;
            foreach (var I in Items)
            {
                N++;
                N += CountItems(I.Children);
            }
            return N;
        }

        private bool IsActionEnabled(string Id)
        {
            var Action = WorkspaceActions.Find(Id);
            if (Action == null) return false;
            if (Id == WorkspaceActionIds.ImageOpen) return !_busy;
            if (_busy) return false;
            if (!Action.IsAvailable(Workspace)) return false;

            if (Id.StartsWith("fs.", StringComparison.Ordinal) && (Id != WorkspaceActionIds.FsOpenEditor))
                return Workspace.HasOpenedFilesystem;
            if (Id.StartsWith("dtb.", StringComparison.Ordinal))
                return Workspace.HasOpenedDevtree;
            return true;
        }

        private void UpdateActions()
        {
            foreach (var Pair in _menuByAction)
                Pair.Value.IsEnabled = IsActionEnabled(Pair.Key);
            foreach (var Pair in _toolbarByAction)
                Pair.Value.IsEnabled = IsActionEnabled(Pair.Key);

            // The raw-export warning must stay visible on every tab: the toolbar button gets an
            // amber marker and an explicit tooltip while the selected node's Raw blob is stale.
            if (_toolbarByAction.TryGetValue(WorkspaceActionIds.NodeExportRaw, out var ExportButton))
            {
                bool Stale = Workspace.SelectedItem?.RawExportStale == true;
                var Action = WorkspaceActions.Find(WorkspaceActionIds.NodeExportRaw);
                ExportButton.Content = Stale ? "Экспорт (raw)*" : "Экспорт";
                ExportButton.BorderBrush = Stale ? UiTheme.Orange : UiTheme.Border;
                ExportButton.Foreground = Stale ? UiTheme.Orange : UiTheme.TextBrush;
                ToolTip.SetTip(ExportButton, Stale
                    ? "Узел изменён, но не сохранён: raw-экспорт запишет исходный блоб без правок. Сохраните образ (Ctrl+S), чтобы экспортировать изменённый вариант. (Ctrl+E)"
                    : (Action != null ? Action.Description + (String.IsNullOrEmpty(Action.Gesture) ? "" : $"  ({Action.Gesture})") : ""));
            }
        }

        // ------------------------------------------------------------------ image tree

        private void RefreshTree()
        {
            HashSet<string> Expanded = null;
            bool ImageChanged = !String.Equals(_lastTreeImage, Workspace.ImagePath, StringComparison.OrdinalIgnoreCase);
            var CurrentRoots = GetCurrentTreeRoots();
            if (!ImageChanged && CurrentRoots.Count > 0)
            {
                Expanded = new HashSet<string>(StringComparer.Ordinal);
                CollectExpanded(CurrentRoots, Expanded);
            }
            _lastTreeImage = Workspace.ImagePath;

            var WasUpdating = _updating;
            _updating = true;
            try
            {
                var Roots = new List<TreeViewItem>();
                foreach (var Item in Workspace.Tree)
                    Roots.Add(BuildTreeViewItem(Item, Expanded));

                _tree.ItemsSource = Roots;

                var SelectedPath = Workspace.SelectedNodePath;
                var Selected = FindTreeViewItem(Roots, SelectedPath) ?? Roots.FirstOrDefault();
                if (Selected != null)
                {
                    Selected.IsSelected = true;
                    _tree.SelectedItem = Selected;
                }
            }
            finally
            {
                _updating = WasUpdating;
            }
        }

        private TreeViewItem BuildTreeViewItem(ImageTreeItem Item, HashSet<string> Expanded)
        {
            var View = new TreeViewItem
            {
                Header = BuildTreeHeader(Item),
                Tag = Item,
                IsExpanded = Item.IsContainer && (Expanded == null || Expanded.Contains(Item.Path))
            };
            var Style = UiTheme.CategoryStyle(Item.Category);
            AutomationProperties.SetName(View, $"{Style.Label}: {Item.Name}" +
                (String.IsNullOrEmpty(Item.Format) ? "" : $" [{Item.Format}]") + (Item.IsDirty ? " (изменён)" : ""));
            AutomationProperties.SetAutomationId(View, "node:" + Item.Path);
            foreach (var Child in Item.Children)
                View.Items.Add(BuildTreeViewItem(Child, Expanded));
            return View;
        }

        private Control BuildTreeHeader(ImageTreeItem Item)
        {
            var Style = UiTheme.CategoryStyle(Item.Category);
            var Row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Margin = new Thickness(0, 2)
            };
            Row.Children.Add(UiTheme.Badge(Style.Badge, Style.Bg, Style.Fg));
            Row.Children.Add(UiTheme.Text(Item.Name, 13, UiTheme.TextBrush, Item.Category != ImageElementCategory.Container));
            if (!String.IsNullOrEmpty(Item.Format) && Item.Format != Style.Badge)
                Row.Children.Add(UiTheme.MutedText(Item.Format, 11));
            if (Item.IsDirty)
                Row.Children.Add(UiTheme.Text("●", 10, UiTheme.Orange));
            return Row;
        }

        private List<TreeViewItem> GetCurrentTreeRoots()
        {
            if (_tree.ItemsSource is IEnumerable<TreeViewItem> Source)
                return Source.ToList();
            return _tree.Items.OfType<TreeViewItem>().ToList();
        }

        private static void CollectExpanded(IEnumerable<object> Items, HashSet<string> Expanded)
        {
            foreach (var Obj in Items)
            {
                if (Obj is TreeViewItem TVI)
                {
                    if (TVI.IsExpanded && TVI.Tag is ImageTreeItem Item)
                        Expanded.Add(Item.Path);
                    CollectExpanded(TVI.Items, Expanded);
                }
            }
        }

        private static TreeViewItem FindTreeViewItem(IEnumerable<TreeViewItem> Items, string Path)
        {
            foreach (var TVI in Items)
            {
                if ((TVI.Tag is ImageTreeItem Item) && String.Equals(Item.Path, Path ?? "", StringComparison.Ordinal))
                    return TVI;
                var Res = FindTreeViewItem(TVI.Items.OfType<TreeViewItem>(), Path);
                if (Res != null) return Res;
            }
            return null;
        }

        private ImageTreeItem GetSelectedTreeItem()
        {
            if (_tree.SelectedItem is TreeViewItem TVI && TVI.Tag is ImageTreeItem Item)
                return Item;
            return _tree.SelectedItem as ImageTreeItem;
        }

        private void OnTreeSelectionChanged(object Sender, SelectionChangedEventArgs E)
        {
            if (_updating || _busy) return;
            var Item = GetSelectedTreeItem();
            if (Item == null) return;
            Workspace.SelectNode(Item.Path);
            UpdateActions();
            RefreshOverview();
        }

        private async void OnTreeDoubleTapped(object Sender, TappedEventArgs E)
        {
            var Item = GetSelectedTreeItem();
            if (Item == null) return;
            if (Item.CanOpenFilesystem || Item.CanInspectKernel || Item.CanOpenDevtree)
            {
                E.Handled = true;
                await ExecuteActionAsync(WorkspaceActionIds.NodeOpen);
            }
        }

        // ------------------------------------------------------------------ overview tab

        private void RefreshOverview()
        {
            if (_overviewPanel == null) return;
            _overviewPanel.Children.Clear();

            if (!Workspace.HasImage)
            {
                _overviewPanel.Children.Add(BuildWelcomeCard());
                return;
            }

            var Item = Workspace.SelectedItem ?? Workspace.Tree.FirstOrDefault();
            if (Item == null) return;

            bool IsRoot = String.IsNullOrEmpty(Item.Path);
            var Style = UiTheme.CategoryStyle(Item.Category);

            // Header card
            var Header = new StackPanel { Spacing = 10 };
            var TitleRow = new WrapPanel { Orientation = Orientation.Horizontal };
            TitleRow.Children.Add(UiTheme.Badge(Style.Badge, Style.Bg, Style.Fg));
            var Title = UiTheme.Text(Item.Name, 20, UiTheme.TextBrush, true);
            Title.Margin = new Thickness(8, 0, 8, 0);
            TitleRow.Children.Add(Title);
            TitleRow.Children.Add(UiTheme.MutedText(Style.Label, 12));
            if (Item.IsDirty)
            {
                var Dirty = UiTheme.Badge("ИЗМЕНЁН", new SolidColorBrush(Color.Parse("#5A3D10")), UiTheme.Orange);
                Dirty.Margin = new Thickness(8, 0, 0, 0);
                TitleRow.Children.Add(Dirty);
            }
            Header.Children.Add(TitleRow);

            Header.Children.Add(UiTheme.Text(String.IsNullOrEmpty(Item.Description) ? "Описание отсутствует" : Item.Description, 13, UiTheme.Muted, false, false, true));

            if (IsRoot)
            {
                var PathRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                PathRow.Children.Add(UiTheme.MutedText("Файл:", 12));
                PathRow.Children.Add(UiTheme.Text(Workspace.ImagePath, 12, UiTheme.TextBrush, false, true));
                Header.Children.Add(PathRow);
            }

            // Metadata grid
            var Meta = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("170,*"),
                RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto"),
                Margin = new Thickness(0, 4, 0, 0)
            };
            int Row = 0;
            void AddMeta(string Key, string Value)
            {
                var K = UiTheme.MutedText(Key, 12);
                K.Margin = new Thickness(0, 3, 12, 3);
                var V = UiTheme.Text(String.IsNullOrEmpty(Value) ? "—" : Value, 12, UiTheme.TextBrush, false, true, true);
                V.Margin = new Thickness(0, 3, 0, 3);
                Grid.SetRow(K, Row); Grid.SetColumn(K, 0);
                Grid.SetRow(V, Row); Grid.SetColumn(V, 1);
                Meta.Children.Add(K); Meta.Children.Add(V);
                Row++;
            }
            AddMeta("Путь в образе", IsRoot ? "(корень)" : "/" + Item.Path);
            AddMeta("Категория", Style.Label);
            AddMeta("Kind / формат", $"{Item.Kind} / {(String.IsNullOrEmpty(Item.Format) ? "—" : Item.Format)}");
            if (!String.IsNullOrEmpty(Item.Compression) && Item.Compression != "IH_COMP_NONE")
                AddMeta("Сжатие", Item.Compression);
            if (!String.IsNullOrEmpty(Item.Architecture) || !String.IsNullOrEmpty(Item.ImageType))
                AddMeta("Arch / OS / type", $"{FriendlyEnum(Item.Architecture)} / {FriendlyEnum(Item.OperatingSystem)} / {FriendlyEnum(Item.ImageType)}");
            AddMeta("Размер (raw)", $"{Item.Size} байт · {UiTheme.FormatSize(Item.Size)}");
            AddMeta("Смещение в родителе", UiTheme.FormatHex(Item.Offset));
            if (!String.IsNullOrEmpty(Item.Container))
                AddMeta("Контейнер", Item.Container);
            Header.Children.Add(Meta);

            _overviewPanel.Children.Add(UiTheme.CardBox(Header));

            if (Item.RawExportStale)
                _overviewPanel.Children.Add(BuildStaleRawExportNotice(Item));

            // Action card
            var Actions = new WrapPanel { Orientation = Orientation.Horizontal };
            void AddActionButton(string Id, bool Primary = false, string Text = null)
            {
                var A = WorkspaceActions.Find(Id);
                if (A == null) return;
                var Btn = UiTheme.Button(Text ?? A.Title, Primary, A.Description + (String.IsNullOrEmpty(A.Gesture) ? "" : $" ({A.Gesture})"));
                Btn.Margin = new Thickness(0, 0, 8, 8);
                Btn.IsEnabled = IsActionEnabled(Id);
                Btn.Click += async (_, _) => await ExecuteActionAsync(Id);
                Actions.Children.Add(Btn);
            }

            if (Item.CanOpenFilesystem) AddActionButton(WorkspaceActionIds.NodeOpen, true, "Открыть в редакторе ФС");
            else if (Item.CanInspectKernel) AddActionButton(WorkspaceActionIds.NodeOpen, true, "Просмотр ядра");
            else if (Item.CanOpenDevtree) AddActionButton(WorkspaceActionIds.NodeOpen, true, "Редактор DTB");

            AddActionButton(WorkspaceActionIds.NodeExportRaw, false,
                IsRoot ? "Экспортировать образ…" : Item.RawExportStale ? "Экспорт узла (raw, исходный блоб)…" : "Экспорт узла (raw)…");
            if (Item.CanReplace) AddActionButton(WorkspaceActionIds.NodeReplace);
            if (Item.CanDrop) AddActionButton(WorkspaceActionIds.NodeDrop);

            var ActionsPanel = new StackPanel { Spacing = 6 };
            ActionsPanel.Children.Add(UiTheme.Text("ДЕЙСТВИЯ", 11, UiTheme.Accent, true));
            ActionsPanel.Children.Add(Actions);
            if (IsRoot)
            {
                ActionsPanel.Children.Add(UiTheme.MutedText("После правок нажмите «Сохранить» (Ctrl+S) — образ пересобирается во временный файл и заменяет исходный только при успехе.", 11, true));
            }
            _overviewPanel.Children.Add(UiTheme.CardBox(ActionsPanel));

            // Contextual hint card
            if (Item.IsContainer && Item.Children.Length > 0)
            {
                var Hints = new StackPanel { Spacing = 6 };
                Hints.Children.Add(UiTheme.Text("СОДЕРЖИМОЕ КОНТЕЙНЕРА", 11, UiTheme.Accent, true));
                Hints.Children.Add(UiTheme.Text($"Дочерних элементов: {Item.Children.Length}. Выберите элемент в дереве слева; двойной клик открывает ФС, ядро или DTB.", 12, UiTheme.TextBrush, false, false, true));
                _overviewPanel.Children.Add(UiTheme.CardBox(Hints));
            }

            if (Workspace.IsLargeReadOnly)
            {
                var Warn = new StackPanel { Spacing = 6 };
                Warn.Children.Add(UiTheme.Text("ТОЛЬКО ЧТЕНИЕ", 11, UiTheme.Orange, true));
                Warn.Children.Add(UiTheme.Text("Образ слишком велик для build plan: доступны просмотр дерева, редактор ФС (без сохранения) и экспорт узлов.", 12, UiTheme.TextBrush, false, false, true));
                _overviewPanel.Children.Add(UiTheme.CardBox(Warn, 14, new SolidColorBrush(Color.Parse("#2A2114"))));
            }
        }

        /// <summary>
        /// Amber notice shown for a node whose in-memory edits are not yet in its Raw blob:
        /// raw export would write the old bytes until the image is saved.
        /// </summary>
        private Control BuildStaleRawExportNotice(ImageTreeItem Item)
        {
            var Panel = new StackPanel { Spacing = 6 };
            var Top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            Top.Children.Add(UiTheme.Badge("RAW-ЭКСПОРТ", new SolidColorBrush(Color.Parse("#5A3D10")), UiTheme.Orange));
            Top.Children.Add(UiTheme.Text("В экспорт попадёт исходный блоб без несохранённых правок", 13, UiTheme.Orange, true));
            Panel.Children.Add(Top);
            Panel.Children.Add(UiTheme.Text(
                $"Узел «{Item.Name}» изменён, но образ ещё не пересобран. Экспорт (raw, Ctrl+E) сейчас запишет старые байты. " +
                "Сохраните образ (Ctrl+S) — после пересборки экспорт этого узла отдаст уже изменённый блоб.",
                12, UiTheme.TextBrush, false, false, true));
            return new Border
            {
                Background = new SolidColorBrush(Color.Parse("#2E2412")),
                BorderBrush = new SolidColorBrush(Color.Parse("#7A561C")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14),
                Child = Panel
            };
        }

        private static string FriendlyEnum(string Value)
        {
            if (String.IsNullOrEmpty(Value) || Value.EndsWith("INVALID", StringComparison.OrdinalIgnoreCase))
                return "—";
            return Value.Replace("IH_ARCH_", "").Replace("IH_OS_", "").Replace("IH_TYPE_", "").Replace("IH_COMP_", "");
        }

        private Control BuildWelcomeCard()
        {
            var Panel = new StackPanel { Spacing = 14 };
            Panel.Children.Add(UiTheme.Text("Редактор образов и прошивок", 24, UiTheme.TextBrush, true));
            Panel.Children.Add(UiTheme.Text(
                "Откройте образ перетаскиванием файла в окно, через «Файл → Открыть» или контекстное меню проводника. Формат определяется автоматически; при необходимости выберите принудительный формат слева.",
                14, UiTheme.Muted, false, false, true));

            var Open = UiTheme.Button("Открыть образ…  (Ctrl+O)", true);
            Open.HorizontalAlignment = HorizontalAlignment.Left;
            Open.Click += async (_, _) => await ExecuteActionAsync(WorkspaceActionIds.ImageOpen);
            Panel.Children.Add(Open);

            var Features = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
            void Feature(string Title, string Text)
            {
                var Row = new StackPanel { Spacing = 2 };
                Row.Children.Add(UiTheme.Text(Title, 13, UiTheme.TextBrush, true));
                Row.Children.Add(UiTheme.MutedText(Text, 12, true));
                Features.Children.Add(Row);
            }
            Feature("Дерево содержимого", "Файловые системы, ядра, DTB и контейнеры/загрузчики помечаются цветными метками. Узлы можно экспортировать (Ctrl+E), заменять (Ctrl+R) и удалять из пересобираемого контейнера.");
            Feature("Просмотр ядра", "Версия, banner, vermagic, командная строка, встроенный .config, признаки и initramfs.");
            Feature("Редактор Device Tree", "Просмотр и правка значений свойств в синтаксисе dtc, добавление и удаление свойств и узлов, применение overlay.");
            Feature("Двухпанельный ФС редактор", "Как в Total Commander / FAR: локальные файлы слева, содержимое образа справа, F5/F7/F2/F8, перетаскивание мышью и файлов из проводника.");
            Feature("Сетевые сервисы", "SFTP и NFS для открытой ФС, TFTP для частей образа и локальных файлов.");
            Panel.Children.Add(UiTheme.CardBox(Features, 14, UiTheme.CardAlt));

            return UiTheme.CardBox(Panel, 24);
        }

        // ------------------------------------------------------------------ action dispatcher

        internal bool IsBusy => _busy;

        private FormatOption GetSelectedFormat() => _formatCombo?.SelectedItem as FormatOption;

        internal async Task ExecuteActionAsync(string Id)
        {
            if (_busy && Id != WorkspaceActionIds.ImageOpen) return;

            switch (Id)
            {
                case WorkspaceActionIds.ImageOpen:
                    await OpenImageFlowAsync();
                    return;
                case WorkspaceActionIds.ImageSave:
                    await SaveFlowAsync(false);
                    return;
                case WorkspaceActionIds.ImageSaveAs:
                    await SaveFlowAsync(true);
                    return;
                case WorkspaceActionIds.ImageRefresh:
                    await RefreshImageFlowAsync();
                    return;
                case WorkspaceActionIds.ImageClose:
                    Workspace.CloseImage();
                    _kernelView.Clear();
                    _dtbView.Clear();
                    _fsView.OnImageChanged();
                    _tabs.SelectedItem = _tabOverview;
                    RefreshAll();
                    SetStatus("Образ закрыт", false, false);
                    return;
                case WorkspaceActionIds.NodeOpen:
                    await OpenSelectedNodeAsync();
                    return;
                case WorkspaceActionIds.NodeExportRaw:
                    await ExportNodeFlowAsync();
                    return;
                case WorkspaceActionIds.NodeReplace:
                    await ReplaceNodeFlowAsync();
                    return;
                case WorkspaceActionIds.NodeDrop:
                    await DropNodeFlowAsync();
                    return;
                case WorkspaceActionIds.FsOpenEditor:
                    if (Workspace.SelectedItem?.CanOpenFilesystem == true)
                        await OpenFsEditorAsync(Workspace.SelectedItem.Path);
                    return;
                case WorkspaceActionIds.FsProperties:
                case WorkspaceActionIds.FsCopy:
                case WorkspaceActionIds.FsMkdir:
                case WorkspaceActionIds.FsDelete:
                case WorkspaceActionIds.FsRename:
                case WorkspaceActionIds.FsUp:
                case WorkspaceActionIds.FsRefresh:
                    if ((_tabs.SelectedItem == _tabFs) && Workspace.HasOpenedFilesystem)
                        await _fsView.ExecuteActionAsync(Id);
                    else
                        SetStatus("Откройте вкладку «ФС редактор» для работы с файлами", true, false);
                    return;
                case WorkspaceActionIds.DtbSetProperty:
                case WorkspaceActionIds.DtbAddProperty:
                case WorkspaceActionIds.DtbDeleteProperty:
                case WorkspaceActionIds.DtbAddNode:
                case WorkspaceActionIds.DtbDeleteNode:
                case WorkspaceActionIds.DtbRefresh:
                    if ((_tabs.SelectedItem == _tabDtb) && Workspace.HasOpenedDevtree)
                        await _dtbView.ExecuteActionAsync(Id);
                    else
                        SetStatus("Откройте вкладку «Device Tree»", true, false);
                    return;
                case WorkspaceActionIds.ServiceStart:
                case WorkspaceActionIds.ServiceStop:
                case WorkspaceActionIds.ServiceRefresh:
                    await _servicesView.ExecuteActionAsync(Id);
                    return;
            }
        }

        private async Task OpenImageFlowAsync()
        {
            var Path = await PickOpenFileAsync("Открыть образ");
            if (String.IsNullOrEmpty(Path)) return;
            await OpenImageAsync(Path, GetSelectedFormat());
        }

        internal async Task OpenImageAsync(string Path, FormatOption ForceFormat)
        {
            var Format = ForceFormat?.Value;
            if (String.Equals(Format, "auto", StringComparison.OrdinalIgnoreCase))
                Format = null;

            var Res = await RunWorkspaceAsync("Открытие и разбор образа…", () => Workspace.OpenImage(Path, Format), false);
            if (Res.Success)
            {
                _kernelView.Clear();
                _dtbView.Clear();
                _fsView.OnImageChanged();
                _tabs.SelectedItem = _tabOverview;
                SetStatus(Res.Message, false, true);
            }
            else
            {
                SetStatus("Ошибка открытия: " + Res.Error, true, false);
            }
            RefreshAll();
        }

        private async Task SaveFlowAsync(bool SaveAs)
        {
            if (!Workspace.HasImage) return;
            string Dest = null;
            if (SaveAs)
            {
                Dest = await PickSaveFileAsync("Сохранить образ как", Path.GetFileName(Workspace.ImagePath),
                    Path.GetExtension(Workspace.ImagePath));
                if (String.IsNullOrEmpty(Dest)) return;
            }

            var FsPath = Workspace.OpenedFilesystemNodePath;
            var DtbPath = _dtbView.NodePath;
            var KernelPath = _kernelView.NodePath;
            var CurrentTab = _tabs.SelectedItem;

            var Res = await RunWorkspaceAsync("Пересборка и сохранение образа…", () => Workspace.SaveImage(Dest), false);
            if (Res.Success)
            {
                // SaveImage reopens the written file; restore open editor contexts when their
                // nodes still exist so the workflow is not interrupted by Ctrl+S.
                if (FsPath != null && Workspace.OpenFsNode(FsPath).Success)
                    _fsView.SetActiveFsNode(FsPath);
                if (DtbPath != null)
                {
                    var Tree = Workspace.GetDtbTree(DtbPath);
                    if (Tree.Success) _dtbView.Open(DtbPath, Tree.Value);
                }
                if (KernelPath != null)
                {
                    var Info = Workspace.GetKernelInfo(KernelPath);
                    if (Info.Success) _kernelView.ShowInfo(KernelPath, Info.Value);
                }
            }

            RefreshAll();
            if (Res.Success && CurrentTab != null)
            {
                if ((CurrentTab == _tabFs) && _tabFs.IsEnabled) _tabs.SelectedItem = _tabFs;
                else if ((CurrentTab == _tabDtb) && _tabDtb.IsEnabled) _tabs.SelectedItem = _tabDtb;
                else if ((CurrentTab == _tabKernel) && _tabKernel.IsEnabled) _tabs.SelectedItem = _tabKernel;
                else if (CurrentTab == _tabServices) _tabs.SelectedItem = _tabServices;
            }
            ApplyResult(Res, "Сохранение");
        }

        private async Task RefreshImageFlowAsync()
        {
            if (!Workspace.HasImage) return;
            if (Workspace.IsDirty)
            {
                var Ok = await Dialogs.ConfirmAsync(this, "Перечитать образ",
                    "В образе есть несохранённые изменения. Перечитать файл с диска и потерять изменения?");
                if (!Ok) return;
            }
            var Path = Workspace.ImagePath;
            var Force = Workspace.ForceFormat;
            var Res = await RunWorkspaceAsync("Перечитывание образа…", () => Workspace.OpenImage(Path, Force), false);
            if (Res.Success)
            {
                _kernelView.Clear();
                _dtbView.Clear();
                _fsView.OnImageChanged();
                _tabs.SelectedItem = _tabOverview;
            }
            RefreshAll();
            ApplyResult(Res, "Перечитывание");
        }

        private async Task OpenSelectedNodeAsync()
        {
            var Item = Workspace.SelectedItem;
            if (Item == null) return;
            if (Item.CanOpenFilesystem)
                await OpenFsEditorAsync(Item.Path);
            else if (Item.CanInspectKernel)
                await OpenKernelAsync(Item.Path);
            else if (Item.CanOpenDevtree)
                await OpenDtbEditorAsync(Item.Path);
            else
                SetStatus("Выбранный узел не имеет встроенного редактора (это контейнер или данные)", false, false);
        }

        private async Task OpenFsEditorAsync(string NodePath)
        {
            var Res = await RunWorkspaceAsync("Открытие файловой системы…", () => Workspace.OpenFsNode(NodePath), false);
            if (!Res.Success)
            {
                ApplyResult(Res, "ФС");
                return;
            }
            _fsView.SetActiveFsNode(NodePath);
            _tabFs.IsEnabled = true;
            _tabs.SelectedItem = _tabFs;
            SetStatus(Res.Message, false, true);
            RefreshAll();
        }

        private async Task OpenKernelAsync(string NodePath)
        {
            var Res = await RunWorkspaceAsync<KernelInfoView>("Анализ ядра (banner / vermagic / config)…", () => Workspace.GetKernelInfo(NodePath), false);
            if (!Res.Success)
            {
                ApplyResult(Res, "Ядро");
                RefreshAll();
                return;
            }
            _kernelView.ShowInfo(NodePath, Res.Value);
            _tabKernel.IsEnabled = true;
            _tabs.SelectedItem = _tabKernel;
            SetStatus($"Ядро {(String.IsNullOrEmpty(Res.Value.Version) ? "" : Res.Value.Version)} проанализировано", false, true);
            RefreshAll();
        }

        private async Task OpenDtbEditorAsync(string NodePath)
        {
            var Res = await RunWorkspaceAsync<DtbNodeView>("Загрузка Device Tree…", () => Workspace.GetDtbTree(NodePath), false);
            if (!Res.Success)
            {
                ApplyResult(Res, "DTB");
                RefreshAll();
                return;
            }
            _dtbView.Open(NodePath, Res.Value);
            _tabDtb.IsEnabled = true;
            _tabs.SelectedItem = _tabDtb;
            SetStatus("Device Tree открыт для просмотра и правки", false, true);
            RefreshAll();
        }

        private async Task ExportNodeFlowAsync()
        {
            var Item = Workspace.SelectedItem;
            if (Item == null) return;
            if (Item.RawExportStale)
            {
                var Proceed = await Dialogs.ConfirmAsync(this, "RAW-экспорт без несохранённых правок",
                    $"Узел «{Item.Name}» изменён, но образ ещё не сохранён.\n\n" +
                    "Экспорт (raw) запишет исходный блоб без ваших правок.\n" +
                    "Чтобы экспортировать изменённый вариант, сначала сохраните образ (Ctrl+S).",
                    "Всё равно экспортировать", "Отмена");
                if (!Proceed)
                {
                    SetStatus("Экспорт отменён: сохраните образ (Ctrl+S), чтобы экспортировать изменённый узел", false, false);
                    return;
                }
            }
            var NodePath = Item.Path;
            var Suggested = String.IsNullOrEmpty(NodePath)
                ? Path.GetFileName(Workspace.ImagePath)
                : (Item.Name + (String.IsNullOrEmpty(Item.Format) ? ".bin" : "." + Item.Format.Replace('.', '_')));
            var Dest = await PickSaveFileAsync("Экспорт узла (raw)", Suggested, Path.GetExtension(Suggested));
            if (String.IsNullOrEmpty(Dest)) return;

            var Res = await RunWorkspaceAsync("Экспорт узла…", () => Workspace.ExportNode(NodePath, Dest));
            ApplyResult(Res, "Экспорт");
        }

        private async Task ReplaceNodeFlowAsync()
        {
            var Item = Workspace.SelectedItem;
            if (Item == null || !Item.CanReplace) return;
            var Source = await PickOpenFileAsync($"Заменить узел «{Item.Name}» блобом");
            if (String.IsNullOrEmpty(Source)) return;

            var NodePath = Item.Path;
            var Ok = await Dialogs.ConfirmAsync(this, "Заменить узел",
                $"Заменить «{Item.Name}» ({Item.Format}) содержимым файла\n{Path.GetFileName(Source)}?\n\nИзменение попадёт в образ после сохранения (Ctrl+S).",
                "Заменить");
            if (!Ok) return;

            var Res = await RunWorkspaceAsync("Замена узла…", () => Workspace.ReplaceNode(NodePath, Source));
            ApplyResult(Res, "Замена узла");
        }

        private async Task DropNodeFlowAsync()
        {
            var Item = Workspace.SelectedItem;
            if (Item == null || !Item.CanDrop) return;
            var Ok = await Dialogs.ConfirmAsync(this, "Удалить узел из контейнера",
                $"Исключить «{Item.Name}» ({Item.Format}) из контейнера при следующей сборке?\n\nИсходный файл не изменится до сохранения (Ctrl+S).",
                "Удалить");
            if (!Ok) return;

            var NodePath = Item.Path;
            var Res = await RunWorkspaceAsync("Удаление узла из плана сборки…", () => Workspace.DropNode(NodePath));
            ApplyResult(Res, "Удаление узла");
        }

        // ------------------------------------------------------------------ pickers

        internal async Task<string> PickOpenFileAsync(string Title)
        {
            try
            {
                var Files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = Title,
                    AllowMultiple = false
                });
                return Files.Count > 0 ? (Files[0].TryGetLocalPath() ?? Files[0].Path?.LocalPath) : null;
            }
            catch (Exception E)
            {
                SetStatus("Диалог выбора файла недоступен: " + E.Message, true, false);
                return null;
            }
        }

        internal async Task<string> PickSaveFileAsync(string Title, string SuggestedName, string DefaultExtension = null)
        {
            try
            {
                var File = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = Title,
                    SuggestedFileName = SuggestedName,
                    DefaultExtension = String.IsNullOrEmpty(DefaultExtension) ? null : DefaultExtension.TrimStart('.'),
                    ShowOverwritePrompt = true
                });
                return File != null ? (File.TryGetLocalPath() ?? File.Path?.LocalPath) : null;
            }
            catch (Exception E)
            {
                SetStatus("Диалог сохранения недоступен: " + E.Message, true, false);
                return null;
            }
        }

        internal async Task<string> PickFolderAsync(string Title)
        {
            try
            {
                var Folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = Title,
                    AllowMultiple = false
                });
                return Folders.Count > 0 ? (Folders[0].TryGetLocalPath() ?? Folders[0].Path?.LocalPath) : null;
            }
            catch (Exception E)
            {
                SetStatus("Диалог выбора каталога недоступен: " + E.Message, true, false);
                return null;
            }
        }

        // ------------------------------------------------------------------ keyboard shortcuts

        private bool IsTextInputFocused()
        {
            try
            {
                return FocusManager?.GetFocusedElement() is TextBox;
            }
            catch
            {
                return false;
            }
        }

        private async void OnWindowKeyDown(object Sender, KeyEventArgs E)
        {
            if (_busy) return;
            var Ctrl = E.KeyModifiers.HasFlag(KeyModifiers.Control);
            var Shift = E.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var Alt = E.KeyModifiers.HasFlag(KeyModifiers.Alt);
            var OnFsTab = _tabs.SelectedItem == _tabFs;
            var OnDtbTab = _tabs.SelectedItem == _tabDtb;
            var TextFocused = IsTextInputFocused();

            if (Alt && E.Key == Key.Enter && OnFsTab)
            {
                E.Handled = true;
                await ExecuteActionAsync(WorkspaceActionIds.FsProperties);
                return;
            }

            string ActionId = null;

            if (Ctrl && !Alt)
            {
                if (E.Key == Key.O && !Shift) ActionId = WorkspaceActionIds.ImageOpen;
                else if (E.Key == Key.S && !Shift) ActionId = WorkspaceActionIds.ImageSave;
                else if (E.Key == Key.S && Shift) ActionId = WorkspaceActionIds.ImageSaveAs;
                else if (E.Key == Key.W) ActionId = WorkspaceActionIds.ImageClose;
                else if (E.Key == Key.E) ActionId = WorkspaceActionIds.NodeExportRaw;
                else if (E.Key == Key.R && !Shift) ActionId = WorkspaceActionIds.NodeReplace;
                else if (E.Key == Key.R && Shift) ActionId = WorkspaceActionIds.ImageRefresh;
                else if (E.Key == Key.F5 && Shift && OnFsTab) ActionId = WorkspaceActionIds.FsRefresh;
                else if (E.Key == Key.Enter && OnDtbTab) ActionId = WorkspaceActionIds.DtbSetProperty;
            }
            else if (!Alt && !Ctrl)
            {
                switch (E.Key)
                {
                    case Key.F3:
                        if (!TextFocused) ActionId = WorkspaceActionIds.FsOpenEditor;
                        break;
                    case Key.F4:
                        ActionId = WorkspaceActionIds.NodeOpen;
                        break;
                    case Key.F5:
                        if (OnFsTab) ActionId = WorkspaceActionIds.FsCopy;
                        else if (OnDtbTab) ActionId = WorkspaceActionIds.DtbRefresh;
                        break;
                    case Key.F7:
                        if (OnFsTab) ActionId = WorkspaceActionIds.FsMkdir;
                        break;
                    case Key.F8:
                        if (OnFsTab) ActionId = WorkspaceActionIds.FsDelete;
                        break;
                    case Key.F2:
                        if (OnFsTab) ActionId = WorkspaceActionIds.FsRename;
                        break;
                    case Key.Back:
                        if (OnFsTab) ActionId = WorkspaceActionIds.FsUp;
                        break;
                    case Key.Delete:
                        if (OnFsTab) ActionId = WorkspaceActionIds.FsDelete;
                        else if (OnDtbTab) ActionId = WorkspaceActionIds.DtbDeleteProperty;
                        else if (!TextFocused) ActionId = WorkspaceActionIds.NodeDrop;
                        break;
                    case Key.Insert:
                        if (OnDtbTab) ActionId = WorkspaceActionIds.DtbAddNode;
                        break;
                }
            }

            if (ActionId == null) return;
            if (TextFocused && !Ctrl) return;

            E.Handled = true;
            await ExecuteActionAsync(ActionId);
        }

        // ------------------------------------------------------------------ window drag & drop (open image)

        private void OnWindowDragOver(object Sender, DragEventArgs E)
        {
            if (E.Handled) return;
            E.DragEffects = E.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
            E.Handled = true;
        }

        private async void OnWindowDrop(object Sender, DragEventArgs E)
        {
            if (E.Handled) return;
            var Files = E.Data.GetFiles();
            if (Files == null) return;
            var Path = Files.Select(F => F.TryGetLocalPath() ?? F.Path?.LocalPath)
                .FirstOrDefault(P => !String.IsNullOrEmpty(P) && File.Exists(P));
            if (String.IsNullOrEmpty(Path)) return;
            E.Handled = true;
            await OpenImageAsync(Path, GetSelectedFormat());
        }
    }
}
