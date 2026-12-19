using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using NyaImageTool.Ui.Core;
using NyaImageTool.Ui.Core.Actions;
using NyaImageTool.Ui.Core.Models;

namespace NyaImageTool.Gui.Views
{
    /// <summary>Device Tree viewer/editor: node tree, properties, dtc-style value editing.</summary>
    internal sealed class DtbEditorView : UserControl
    {
        private readonly MainWindow _host;
        private ImageWorkspace W => _host.Workspace;

        private TreeView _tree;
        private ListBox _propList;
        private TextBox _propNameBox;
        private TextBox _propValueBox;
        private TextBlock _nodeTitle;
        private TextBlock _summaryText;
        private StackPanel _editorPanel;
        private Button _applyBtn;
        private Button _deletePropBtn;
        private Button _addNodeBtn;
        private Button _deleteNodeBtn;

        private DtbNodeView _root;
        private string _nodePath;
        private string _selectedPath = "/";
        private DtbPropertyView _selectedProperty;
        private string _pendingSelectPath;
        private string _pendingSelectProperty;
        private bool _updating;

        public string NodePath => _nodePath;

        public DtbEditorView(MainWindow Host)
        {
            _host = Host;
            Content = BuildContent();
        }

        // ------------------------------------------------------------------ layout

        private Control BuildContent()
        {
            var Root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            var Hint = UiTheme.MutedText(
                "Выберите узел слева, затем свойство справа. Значения в синтаксисе dtc: \"строка\", <0x1 0x2> (32-битные ячейки), [00 ff] (байты). Ctrl+Enter — применить, Insert — добавить узел, Delete — удалить свойство.",
                11, true);
            Hint.Margin = new Thickness(8, 8, 8, 6);
            Grid.SetRow(Hint, 0);
            Root.Children.Add(Hint);

            var Main = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("320,*"),
                Margin = new Thickness(8, 2, 8, 8)
            };

            // Left: tree
            var Left = new Border
            {
                Background = UiTheme.Panel,
                BorderBrush = UiTheme.Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10)
            };
            var LeftGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            _summaryText = UiTheme.Text("DEVICE TREE", 11, UiTheme.Accent, true);
            _summaryText.Margin = new Thickness(0, 0, 0, 8);
            Grid.SetRow(_summaryText, 0);
            LeftGrid.Children.Add(_summaryText);

            _tree = new TreeView
            {
                Background = UiTheme.CardAlt,
                Padding = new Thickness(4),
                SelectionMode = SelectionMode.Single
            };
            ScrollViewer.SetVerticalScrollBarVisibility(_tree, ScrollBarVisibility.Auto);
            _tree.SelectionChanged += OnTreeSelectionChanged;
            Grid.SetRow(_tree, 1);
            LeftGrid.Children.Add(_tree);
            Left.Child = LeftGrid;
            Grid.SetColumn(Left, 0);
            Main.Children.Add(Left);

            // Right: node properties + editor
            _editorPanel = new StackPanel { Spacing = 10, Margin = new Thickness(12, 0, 0, 0) };
            _nodeTitle = UiTheme.Text("DTB не открыт", 17, UiTheme.TextBrush, true, true);
            _nodeTitle.TextTrimming = TextTrimming.CharacterEllipsis;
            _editorPanel.Children.Add(_nodeTitle);

            var PropsCard = new StackPanel { Spacing = 6 };
            PropsCard.Children.Add(UiTheme.Text("СВОЙСТВА УЗЛА", 11, UiTheme.Accent, true));
            _propList = new ListBox
            {
                Background = UiTheme.CardAlt,
                BorderBrush = UiTheme.Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(3),
                MinHeight = 170,
                MaxHeight = 260,
                SelectionMode = SelectionMode.Single
            };
            ScrollViewer.SetVerticalScrollBarVisibility(_propList, ScrollBarVisibility.Auto);
            _propList.SelectionChanged += OnPropertySelectionChanged;
            PropsCard.Children.Add(_propList);
            _editorPanel.Children.Add(UiTheme.CardBox(PropsCard));

            var EditCard = new StackPanel { Spacing = 8 };
            EditCard.Children.Add(UiTheme.Text("РЕДАКТИРОВАНИЕ СВОЙСТВА", 11, UiTheme.Accent, true));
            var EditGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("110,*"),
                RowDefinitions = new RowDefinitions("Auto,Auto")
            };
            var NameLabel = UiTheme.MutedText("Свойство", 12);
            NameLabel.Margin = new Thickness(0, 0, 8, 8);
            Grid.SetRow(NameLabel, 0); Grid.SetColumn(NameLabel, 0);
            EditGrid.Children.Add(NameLabel);

            _propNameBox = new TextBox
            {
                Watermark = "имя свойства, например bootargs",
                FontFamily = UiTheme.MonoFont,
                FontSize = 13,
                MinHeight = 32,
                Margin = new Thickness(0, 0, 0, 8)
            };
            _propNameBox.KeyDown += OnEditorKeyDown;
            Grid.SetRow(_propNameBox, 0); Grid.SetColumn(_propNameBox, 1);
            EditGrid.Children.Add(_propNameBox);

            var ValueLabel = UiTheme.MutedText("Значение", 12);
            ValueLabel.Margin = new Thickness(0, 0, 8, 0);
            ValueLabel.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRow(ValueLabel, 1); Grid.SetColumn(ValueLabel, 0);
            EditGrid.Children.Add(ValueLabel);

            _propValueBox = new TextBox
            {
                Watermark = "\"строка\"  ·  <0x1 0x2>  ·  [00 ff]  ·  пусто = пустое свойство",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = UiTheme.MonoFont,
                FontSize = 13,
                MinHeight = 72,
                MaxHeight = 140
            };
            _propValueBox.KeyDown += OnEditorKeyDown;
            Grid.SetRow(_propValueBox, 1); Grid.SetColumn(_propValueBox, 1);
            EditGrid.Children.Add(_propValueBox);
            EditCard.Children.Add(EditGrid);
            EditCard.Children.Add(UiTheme.MutedText("Строки в кавычках можно перечислять через запятую: \"str1\", \"str2\". Для пустого свойства оставьте значение пустым.", 11, true));

            var EditButtons = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            Button AddButton(string Text, bool Primary, Func<Task> OnClick, string Tooltip)
            {
                var Btn = UiTheme.Button(Text, Primary, Tooltip);
                Btn.Margin = new Thickness(0, 0, 8, 8);
                Btn.Click += async (_, _) => await OnClick();
                EditButtons.Children.Add(Btn);
                return Btn;
            }
            _applyBtn = AddButton("Применить / добавить свойство  (Ctrl+Enter)", true,
                () => ExecuteActionAsync(WorkspaceActionIds.DtbSetProperty), "Разобрать значение и записать его в узел");
            _deletePropBtn = AddButton("Удалить свойство  (Delete)", false,
                () => ExecuteActionAsync(WorkspaceActionIds.DtbDeleteProperty), "Удалить выбранное свойство из узла");
            _addNodeBtn = AddButton("Добавить узел…  (Insert)", false,
                () => ExecuteActionAsync(WorkspaceActionIds.DtbAddNode), "Создать дочерний узел в выбранном узле");
            _deleteNodeBtn = AddButton("Удалить узел", false,
                () => ExecuteActionAsync(WorkspaceActionIds.DtbDeleteNode), "Удалить выбранный узел (кроме корня)");
            var OverlayBtn = AddButton("Применить overlay…", false, ApplyOverlayFlowAsync, "Наложить .dtbo на текущее дерево");
            AddButton("Обновить  (F5)", false, RefreshActionAsync, "Заново прочитать DTB из открытого узла");
            EditCard.Children.Add(EditButtons);
            _editorPanel.Children.Add(UiTheme.CardBox(EditCard));

            Grid.SetColumn(_editorPanel, 1);
            Main.Children.Add(_editorPanel);

            Grid.SetRow(Main, 1);
            Root.Children.Add(Main);
            return Root;
        }

        private async void OnEditorKeyDown(object Sender, KeyEventArgs E)
        {
            if (E.Key == Key.Enter && E.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                E.Handled = true;
                await ExecuteActionAsync(WorkspaceActionIds.DtbSetProperty);
            }
        }

        // ------------------------------------------------------------------ open / refresh

        internal void Open(string NodePath, DtbNodeView Tree)
        {
            _nodePath = NodePath;
            _root = Tree;
            _selectedPath = "/";
            _pendingSelectPath = null;
            _pendingSelectProperty = null;
            UpdateTree(true);
        }

        internal void Clear()
        {
            _root = null;
            _nodePath = null;
            _pendingSelectPath = null;
            _pendingSelectProperty = null;
            _updating = true;
            try
            {
                _tree.ItemsSource = null;
                _propList.ItemsSource = null;
                _selectedPath = "/";
                _selectedProperty = null;
                _propNameBox.Text = "";
                _propValueBox.Text = "";
                _nodeTitle.Text = "DTB не открыт";
                _summaryText.Text = "DEVICE TREE";
                _editorPanel.IsEnabled = false;
            }
            finally
            {
                _updating = false;
            }
        }

        internal void RefreshFromWorkspace()
        {
            if ((_tree == null) || _updating) return;
            if (!W.HasOpenedDevtree || (_nodePath == null))
            {
                if (_root != null || String.IsNullOrEmpty(_nodePath)) Clear();
                return;
            }

            var Res = W.GetDtbTree(_nodePath);
            if (!Res.Success)
            {
                Clear();
                return;
            }
            _root = Res.Value;
            if (_pendingSelectPath != null)
            {
                _selectedPath = _pendingSelectPath;
                _pendingSelectPath = null;
            }
            UpdateTree(false);
        }

        private void UpdateTree(bool ExpandAll)
        {
            _updating = true;
            try
            {
                HashSet<string> Expanded = null;
                var CurrentRoots = GetCurrentTreeRoots();
                if (!ExpandAll && CurrentRoots.Count > 0)
                {
                    Expanded = new HashSet<string>(StringComparer.Ordinal);
                    CollectExpanded(CurrentRoots, Expanded);
                }

                int Nodes = 0, Props = 0;
                string RootName = _root?.Name ?? "/";
                CountTree(_root, ref Nodes, ref Props);
                _summaryText.Text = $"DEVICE TREE · узлов: {Nodes} · свойств: {Props} · {RootName}";

                var Roots = new List<TreeViewItem>();
                if (_root != null)
                    Roots.Add(BuildTreeItem(_root, 0, Expanded));
                _tree.ItemsSource = Roots;

                TreeViewItem Target = FindTreeItem(Roots, _selectedPath) ?? Roots.FirstOrDefault();
                if (Target != null)
                {
                    Target.IsSelected = true;
                    _tree.SelectedItem = Target;
                    if (Target.Tag is DtbNodeView Node)
                    {
                        _selectedPath = Node.Path;
                        PopulateProperties(Node, _pendingSelectProperty);
                        _pendingSelectProperty = null;
                    }
                }
                else
                {
                    _propList.ItemsSource = null;
                    _selectedProperty = null;
                    _propNameBox.Text = "";
                    _propValueBox.Text = "";
                }
                _editorPanel.IsEnabled = _root != null;
                UpdateButtons();
            }
            finally
            {
                _updating = false;
            }
        }

        private static void CountTree(DtbNodeView Node, ref int Nodes, ref int Props)
        {
            if (Node == null) return;
            Nodes++;
            Props += Node.Properties.Length;
            foreach (var C in Node.Children)
                CountTree(C, ref Nodes, ref Props);
        }

        private TreeViewItem BuildTreeItem(DtbNodeView Node, int Depth, HashSet<string> Expanded)
        {
            var Row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            Row.Children.Add(UiTheme.Text(Node.Name == "/" ? "/ (root)" : Node.Name, 13, UiTheme.TextBrush, Node.Children.Length > 0));
            Row.Children.Add(UiTheme.MutedText(Node.Properties.Length.ToString(), 11));

            var TVI = new TreeViewItem
            {
                Header = Row,
                Tag = Node,
                IsExpanded = (Depth < 2) || (Expanded != null && Expanded.Contains(Node.Path))
            };
            foreach (var C in Node.Children)
                TVI.Items.Add(BuildTreeItem(C, Depth + 1, Expanded));
            return TVI;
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
                    if (TVI.IsExpanded && TVI.Tag is DtbNodeView Node)
                        Expanded.Add(Node.Path);
                    CollectExpanded(TVI.Items, Expanded);
                }
            }
        }

        private static TreeViewItem FindTreeItem(IEnumerable<TreeViewItem> Items, string Path)
        {
            foreach (var TVI in Items)
            {
                if ((TVI.Tag is DtbNodeView Node) && Node.Path == (Path ?? "/"))
                    return TVI;
                var Res = FindTreeItem(TVI.Items.OfType<TreeViewItem>(), Path);
                if (Res != null) return Res;
            }
            return null;
        }

        private DtbNodeView FindNode(DtbNodeView Node, string Path)
        {
            if (Node == null) return null;
            if (Node.Path == (Path ?? "/")) return Node;
            foreach (var C in Node.Children)
            {
                var Res = FindNode(C, Path);
                if (Res != null) return Res;
            }
            return null;
        }

        private void OnTreeSelectionChanged(object Sender, SelectionChangedEventArgs E)
        {
            if (_updating) return;
            DtbNodeView Node = null;
            if (_tree.SelectedItem is TreeViewItem TVI) Node = TVI.Tag as DtbNodeView;
            else if (_tree.SelectedItem is DtbNodeView Direct) Node = Direct;
            if (Node == null) return;
            _selectedPath = Node.Path;
            _pendingSelectProperty = null;
            _updating = true;
            try
            {
                PopulateProperties(Node, null);
                UpdateButtons();
            }
            finally
            {
                _updating = false;
            }
        }

        private void PopulateProperties(DtbNodeView Node, string SelectPropertyName)
        {
            _nodeTitle.Text = Node.Path == "/" ? $"/ (root)  ·  свойств: {Node.Properties.Length}" : $"{Node.Path}  ·  свойств: {Node.Properties.Length}";
            _selectedProperty = null;
            var Items = new List<ListBoxItem>();
            ListBoxItem SelectItem = null;
            foreach (var P in Node.Properties)
            {
                var Row = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("190,*"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var Name = UiTheme.Text(P.Name, 12, UiTheme.Cyan, true, true);
                Name.TextTrimming = TextTrimming.CharacterEllipsis;
                Name.Margin = new Thickness(6, 0, 8, 0);
                Grid.SetColumn(Name, 0);
                Row.Children.Add(Name);

                var Value = UiTheme.Text(P.RawLength == 0 ? "(пусто)" : P.Value, 12, P.RawLength == 0 ? UiTheme.Muted : UiTheme.TextBrush, false, true);
                Value.TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetColumn(Value, 1);
                Row.Children.Add(Value);

                var LBI = new ListBoxItem
                {
                    Content = Row,
                    Tag = P,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6, 4)
                };
                Items.Add(LBI);
                if (!String.IsNullOrEmpty(SelectPropertyName) && P.Name == SelectPropertyName)
                    SelectItem = LBI;
            }

            _propList.ItemsSource = Items;
            _propNameBox.Text = "";
            _propValueBox.Text = "";
            if (SelectItem != null)
            {
                _propList.SelectedItem = SelectItem;
                _selectedProperty = SelectItem.Tag as DtbPropertyView;
                if (_selectedProperty != null)
                {
                    _propNameBox.Text = _selectedProperty.Name;
                    _propValueBox.Text = _selectedProperty.Value;
                }
            }
        }

        private void OnPropertySelectionChanged(object Sender, SelectionChangedEventArgs E)
        {
            if (_updating) return;
            var P = (_propList.SelectedItem as ListBoxItem)?.Tag as DtbPropertyView;
            _selectedProperty = P;
            if (P != null)
            {
                _propNameBox.Text = P.Name;
                _propValueBox.Text = P.Value;
            }
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            bool HasNode = _root != null;
            bool HasSelection = HasNode && (FindNode(_root, _selectedPath) != null);
            if (_applyBtn != null) _applyBtn.IsEnabled = HasSelection && !_host.IsBusy;
            if (_deletePropBtn != null) _deletePropBtn.IsEnabled = HasSelection && (_selectedProperty != null) && !_host.IsBusy;
            if (_addNodeBtn != null) _addNodeBtn.IsEnabled = HasSelection && !_host.IsBusy;
            if (_deleteNodeBtn != null) _deleteNodeBtn.IsEnabled = HasSelection && (_selectedPath != "/") && !_host.IsBusy;
        }

        // ------------------------------------------------------------------ actions

        private async Task RefreshActionAsync()
        {
            await ExecuteActionAsync(WorkspaceActionIds.DtbRefresh);
        }

        internal async Task ExecuteActionAsync(string Id)
        {
            if (_root == null)
            {
                _host.SetStatus("DTB не открыт", true, false);
                return;
            }
            var Node = FindNode(_root, _selectedPath);
            if (Node == null)
            {
                _host.SetStatus("Узел DTB не выбран", true, false);
                return;
            }

            switch (Id)
            {
                case WorkspaceActionIds.DtbRefresh:
                    RefreshFromWorkspace();
                    _host.SetStatus("Дерево DTB перечитано", false, true);
                    return;

                case WorkspaceActionIds.DtbAddProperty:
                    _selectedProperty = null;
                    _propList.SelectedItem = null;
                    _propNameBox.Text = "";
                    _propValueBox.Text = "";
                    _propNameBox.Focus();
                    UpdateButtons();
                    _host.SetStatus("Введите имя и значение свойства, затем нажмите «Применить / добавить свойство» (Ctrl+Enter)", false, true);
                    return;

                case WorkspaceActionIds.DtbSetProperty:
                    {
                        var Name = (_propNameBox.Text ?? "").Trim();
                        if (Name.Length == 0)
                        {
                            _host.SetStatus("Укажите имя свойства", true, false);
                            _propNameBox.Focus();
                            return;
                        }
                        var Value = _propValueBox.Text ?? "";
                        var Path = _selectedPath;
                        _pendingSelectPath = Path;
                        _pendingSelectProperty = Name;
                        await _host.RunWorkspaceAsync("Запись свойства DTB…", () => W.SetDtbProperty(Path, Name, Value));
                        return;
                    }

                case WorkspaceActionIds.DtbDeleteProperty:
                    {
                        if (_selectedProperty == null)
                        {
                            _host.SetStatus("Выберите свойство в списке для удаления", true, false);
                            return;
                        }
                        var PropName = _selectedProperty.Name;
                        var Path = _selectedPath;
                        var Ok = await Dialogs.ConfirmAsync(_host, "Удалить свойство DTB", $"Удалить свойство «{PropName}» из узла {Path}?", "Удалить");
                        if (!Ok) return;
                        _pendingSelectPath = Path;
                        _pendingSelectProperty = null;
                        await _host.RunWorkspaceAsync("Удаление свойства DTB…", () => W.DeleteDtbProperty(Path, PropName));
                        return;
                    }

                case WorkspaceActionIds.DtbAddNode:
                    {
                        var Parent = _selectedPath;
                        var Name = await Dialogs.PromptAsync(_host, "Добавить узел DTB", $"Имя нового узла внутри {Parent}", "new-node");
                        if (Name == null) return;
                        _pendingSelectPath = Parent == "/" ? "/" + Name : Parent + "/" + Name;
                        _pendingSelectProperty = null;
                        await _host.RunWorkspaceAsync("Добавление узла DTB…", () => W.AddDtbNode(Parent, Name));
                        return;
                    }

                case WorkspaceActionIds.DtbDeleteNode:
                    {
                        if (_selectedPath == "/")
                        {
                            _host.SetStatus("Нельзя удалить корневой узел DTB", true, false);
                            return;
                        }
                        var Path = _selectedPath;
                        var Slash = Path.LastIndexOf('/');
                        var ParentPath = Slash <= 0 ? "/" : Path.Substring(0, Slash);
                        var Ok = await Dialogs.ConfirmAsync(_host, "Удалить узел DTB", $"Удалить узел {Path} со всеми свойствами и дочерними узлами?", "Удалить");
                        if (!Ok) return;
                        _pendingSelectPath = ParentPath;
                        _pendingSelectProperty = null;
                        await _host.RunWorkspaceAsync("Удаление узла DTB…", () => W.DeleteDtbNode(Path));
                        return;
                    }
            }
        }

        private async Task ApplyOverlayFlowAsync()
        {
            if (_root == null) return;
            var File = await _host.PickOpenFileAsync("Применить overlay (.dtbo)");
            if (String.IsNullOrEmpty(File)) return;
            _pendingSelectPath = "/";
            _pendingSelectProperty = null;
            await _host.RunWorkspaceAsync("Применение overlay…", () => W.ApplyDtbOverlay(File));
        }
    }
}
