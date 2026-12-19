using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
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
    /// <summary>
    /// Modal editor for universal file metadata of one image filesystem item: 12-bit POSIX mode
    /// (rwx + suid/sgid/sticky), uid/gid, created/modified UTC timestamps and xattrs. Fields that
    /// the active filesystem writer cannot preserve are disabled and explained in the header.
    /// </summary>
    internal sealed class FsPropertiesDialog : Window
    {
        private readonly MainWindow _host;
        private ImageWorkspace W => _host.Workspace;
        private readonly string _fsPath;
        private readonly FsPropertyCapabilities _support;
        private readonly Dictionary<string, byte[]> _xattrs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly Dictionary<uint, CheckBox> _modeBits = new Dictionary<uint, CheckBox>();

        private TextBlock _octalText;
        private TextBox _uidBox, _gidBox, _createdBox, _modifiedBox;
        private TextBlock _userHint, _groupHint, _errorText;
        private TextBox _xattrName, _xattrValue;
        private ListBox _xattrList;
        private Button _xattrWrite, _xattrDelete, _xattrClear, _applyBtn, _nowBtn;
        private bool _loading;
        private bool _applying;

        public FsPropertiesDialog(MainWindow Host, string FsPath, FsItemProperties Props)
        {
            _host = Host;
            _fsPath = FsPath;
            _support = Props.Support ?? new FsPropertyCapabilities();
            _initialMode = Props.Mode & 0xFFF;
            foreach (var X in Props.Xattrs)
                _xattrs[X.Key] = X.Value != null ? (byte[])X.Value.Clone() : Array.Empty<byte>();

            Title = $"Свойства — {Props.Name}";
            Width = 760;
            Height = 800;
            MinWidth = 680;
            MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = UiTheme.Bg;
            ShowInTaskbar = false;

            Content = BuildContent(Props);
        }

        // ------------------------------------------------------------------ layout

        private Control BuildContent(FsItemProperties Props)
        {
            var Root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };

            var Panel = new StackPanel { Spacing = 12, Margin = new Thickness(18, 16, 18, 12) };
            Panel.Children.Add(BuildHeader(Props));
            Panel.Children.Add(BuildModeCard());
            Panel.Children.Add(BuildOwnerCard(Props));
            Panel.Children.Add(BuildTimeCard(Props));
            Panel.Children.Add(BuildXattrCard());

            var Scroll = new ScrollViewer
            {
                Content = Panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Grid.SetRow(Scroll, 0);
            Root.Children.Add(Scroll);

            // Bottom bar
            var Bottom = new Border
            {
                Background = UiTheme.Panel,
                BorderBrush = UiTheme.Border,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(18, 10)
            };
            var BottomGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            _errorText = UiTheme.Text("", 12, UiTheme.Red, false, false, true);
            _errorText.VerticalAlignment = VerticalAlignment.Center;
            _errorText.Margin = new Thickness(0, 0, 12, 0);
            Grid.SetColumn(_errorText, 0);
            BottomGrid.Children.Add(_errorText);

            var Cancel = UiTheme.Button("Отмена");
            Cancel.MinWidth = 110;
            Cancel.Margin = new Thickness(0, 0, 8, 0);
            Cancel.Click += (_, _) => Close();
            Grid.SetColumn(Cancel, 1);
            BottomGrid.Children.Add(Cancel);

            _applyBtn = UiTheme.Button("Применить", true);
            _applyBtn.MinWidth = 120;
            _applyBtn.Click += async (_, _) => await ApplyAsync();
            Grid.SetColumn(_applyBtn, 2);
            BottomGrid.Children.Add(_applyBtn);

            Bottom.Child = BottomGrid;
            Grid.SetRow(Bottom, 1);
            Root.Children.Add(Bottom);

            KeyDown += async (_, E) =>
            {
                if (E.Key == Avalonia.Input.Key.Escape) Close();
                else if (E.Key == Avalonia.Input.Key.Enter && E.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control))
                {
                    E.Handled = true;
                    await ApplyAsync();
                }
            };

            return Root;
        }

        private Control BuildHeader(FsItemProperties Props)
        {
            var Stack = new StackPanel { Spacing = 8 };
            var TitleRow = new WrapPanel { Orientation = Orientation.Horizontal };

            var Type = Props.ItemType.ToUpperInvariant();
            var Badge = UiTheme.Badge(Type.Length > 5 ? Type.Substring(0, 5) : Type,
                new SolidColorBrush(Color.Parse("#233247")), UiTheme.Cyan);
            Badge.Margin = new Thickness(0, 0, 10, 0);
            TitleRow.Children.Add(Badge);

            var Name = UiTheme.Text(Props.Name, 20, UiTheme.TextBrush, true);
            Name.Margin = new Thickness(0, 0, 12, 0);
            TitleRow.Children.Add(Name);
            if (!String.IsNullOrEmpty(_support.Format))
            {
                var FsBadge = UiTheme.Badge("ФС · " + _support.Format.ToUpperInvariant(),
                    new SolidColorBrush(Color.Parse("#174D42")), new SolidColorBrush(Color.Parse("#8FF0C9")));
                FsBadge.Margin = new Thickness(0, 0, 8, 0);
                TitleRow.Children.Add(FsBadge);
            }
            _octalText = UiTheme.Text(Octal(Props.Mode), 14, UiTheme.Orange, true, true);
            TitleRow.Children.Add(_octalText);
            Stack.Children.Add(TitleRow);

            var PathLine = UiTheme.MutedText("Путь в образе: " + Props.Path, 12, true);
            PathLine.FontFamily = UiTheme.MonoFont;
            Stack.Children.Add(PathLine);

            var Details = new List<string>();
            if (!String.IsNullOrEmpty(Props.Target)) Details.Add("→ " + Props.Target);
            if (Props.Major.HasValue) Details.Add($"устройство {Props.Major}:{Props.Minor ?? 0}");
            if (Props.ItemType == "File") Details.Add($"{Props.Size} байт");
            if (Details.Count > 0)
                Stack.Children.Add(UiTheme.MutedText(String.Join("  ·  ", Details), 12, true));

            if (!String.IsNullOrEmpty(_support.Notes))
            {
                var Warning = new StackPanel { Spacing = 4 };
                var WarnTop = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                WarnTop.Children.Add(UiTheme.Badge("ОГРАНИЧЕНИЯ ФС", new SolidColorBrush(Color.Parse("#5A3D10")), UiTheme.Orange));
                WarnTop.Children.Add(UiTheme.Text("Недоступные свойства отключены", 12, UiTheme.Orange, true));
                Warning.Children.Add(WarnTop);
                Warning.Children.Add(UiTheme.Text(_support.Notes + " Поля ниже можно просматривать, но изменения не будут сохранены этим форматом.", 12, UiTheme.TextBrush, false, false, true));
                var WarnBorder = new Border
                {
                    Background = new SolidColorBrush(Color.Parse("#2E2412")),
                    BorderBrush = new SolidColorBrush(Color.Parse("#7A561C")),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10),
                    Margin = new Thickness(0, 4, 0, 0),
                    Child = Warning
                };
                Stack.Children.Add(WarnBorder);
            }
            else if (!String.IsNullOrEmpty(_support.Format))
            {
                Stack.Children.Add(UiTheme.MutedText("Активная ФС сохраняет права (включая suid/sgid/sticky), владельца, временные метки и xattr.", 11, true));
            }

            return UiTheme.CardBox(Stack);
        }

        private Control BuildModeCard()
        {
            var Stack = new StackPanel { Spacing = 8 };
            Stack.Children.Add(UiTheme.Text("ПРАВА ДОСТУПА · 12 БИТ (RWX + SUID / SGID / STICKY)", 11, UiTheme.Accent, true));

            var Grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("130,90,90,90,120"),
                RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto")
            };

            string[] Columns = { "", "r — чтение", "w — запись", "x — выполнение", "s-бит" };
            for (int C = 0; C < Columns.Length; C++)
            {
                var H = UiTheme.MutedText(Columns[C], 11);
                H.Margin = new Thickness(0, 0, 0, 4);
                Grid.SetRow(H, 0); Grid.SetColumn(H, C);
                Grid.Children.Add(H);
            }

            (string Label, uint R, uint W, uint X, uint S, string SName)[] Rows =
            {
                ("Владелец", 0x100, 0x080, 0x040, 0x800, "SUID"),
                ("Группа", 0x020, 0x010, 0x008, 0x400, "SGID"),
                ("Остальные", 0x004, 0x002, 0x001, 0x200, "Sticky")
            };

            uint Mode = _initialMode;
            for (int R = 0; R < Rows.Length; R++)
            {
                var Def = Rows[R];
                var Label = UiTheme.Text(Def.Label, 12, UiTheme.TextBrush, R == 0);
                Grid.SetRow(Label, R + 1); Grid.SetColumn(Label, 0);
                Grid.Children.Add(Label);

                AddModeCheck(Grid, R + 1, 1, "r", Def.R, Mode);
                AddModeCheck(Grid, R + 1, 2, "w", Def.W, Mode);
                AddModeCheck(Grid, R + 1, 3, "x", Def.X, Mode);
                AddModeCheck(Grid, R + 1, 4, Def.SName, Def.S, Mode);
            }
            Stack.Children.Add(Grid);

            var Hints = UiTheme.MutedText("s-биты: SUID — выполнение от имени владельца, SGID — от имени группы, Sticky — ограничение удаления в каталоге (t).", 11, true);
            Stack.Children.Add(Hints);
            if (!_support.PosixMode)
                Stack.Children.Add(UiTheme.MutedText("Права и s-биты недоступны для записи в активной ФС.", 11, true));

            return UiTheme.CardBox(Stack);
        }

        private uint _initialMode;

        private void AddModeCheck(Grid Grid, int Row, int Column, string Content, uint Bit, uint Mode)
        {
            var Check = new CheckBox
            {
                Content = Content,
                IsChecked = (Mode & Bit) != 0,
                FontFamily = UiTheme.MonoFont,
                FontSize = 12,
                Margin = new Thickness(0, 0, 4, 2)
            };
            bool Enabled = _support.PosixMode && ((Bit & 0xE00) == 0 || _support.SpecialBits);
            Check.IsEnabled = Enabled;
            Check.IsCheckedChanged += (_, _) =>
            {
                if (_loading) return;
                UpdateOctal();
            };
            _modeBits[Bit] = Check;
            Grid.SetRow(Check, Row); Grid.SetColumn(Check, Column);
            Grid.Children.Add(Check);
        }

        private Control BuildOwnerCard(FsItemProperties Props)
        {
            var Stack = new StackPanel { Spacing = 8 };
            Stack.Children.Add(UiTheme.Text("ВЛАДЕЛЕЦ И ГРУППА", 11, UiTheme.Accent, true));
            var Grid = new Grid { ColumnDefinitions = new ColumnDefinitions("150,*"), RowDefinitions = new RowDefinitions("Auto,Auto") };

            var UL = UiTheme.MutedText("Пользователь (UID)", 12);
            UL.Margin = new Thickness(0, 0, 8, 8);
            Grid.SetRow(UL, 0); Grid.SetColumn(UL, 0);
            Grid.Children.Add(UL);

            var URow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 0, 0, 8) };
            _uidBox = new TextBox { Text = Props.User.ToString(), Width = 110, FontFamily = UiTheme.MonoFont, IsEnabled = _support.Owner };
            _userHint = UiTheme.MutedText(DescribeOwner(Props.User, Props.UserName, "пользователь"), 12);
            URow.Children.Add(_uidBox);
            URow.Children.Add(_userHint);
            Grid.SetRow(URow, 0); Grid.SetColumn(URow, 1);
            Grid.Children.Add(URow);

            var GL = UiTheme.MutedText("Группа (GID)", 12);
            GL.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetRow(GL, 1); Grid.SetColumn(GL, 0);
            Grid.Children.Add(GL);

            var GRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            _gidBox = new TextBox { Text = Props.Group.ToString(), Width = 110, FontFamily = UiTheme.MonoFont, IsEnabled = _support.Owner };
            _groupHint = UiTheme.MutedText(DescribeOwner(Props.Group, Props.GroupName, "группа"), 12);
            GRow.Children.Add(_gidBox);
            GRow.Children.Add(_groupHint);
            Grid.SetRow(GRow, 1); Grid.SetColumn(GRow, 1);
            Grid.Children.Add(GRow);

            Stack.Children.Add(Grid);
            Stack.Children.Add(UiTheme.MutedText("Числовые UID/GID — канонические; имя показано для справки из /etc/passwd и /etc/group образа.", 11, true));
            if (!_support.Owner)
                Stack.Children.Add(UiTheme.MutedText("Активная ФС не хранит владельца — поля доступны только для просмотра.", 11, true));
            return UiTheme.CardBox(Stack);
        }

        private static string DescribeOwner(uint Id, string Name, string Kind)
        {
            if (!String.IsNullOrEmpty(Name))
                return $"{Kind}: {Name} ({Id})";
            return String.IsNullOrEmpty(Name) ? $"{Kind} с ID {Id} (имя в /etc/passwd не найдено)" : $"{Kind}: {Name}";
        }

        private Control BuildTimeCard(FsItemProperties Props)
        {
            var Stack = new StackPanel { Spacing = 8 };
            Stack.Children.Add(UiTheme.Text("ВРЕМЕННЫЕ МЕТКИ (UTC)", 11, UiTheme.Accent, true));
            var Grid = new Grid { ColumnDefinitions = new ColumnDefinitions("150,*"), RowDefinitions = new RowDefinitions("Auto,Auto") };

            var CL = UiTheme.MutedText("Создан (birth time)", 12);
            CL.Margin = new Thickness(0, 0, 8, 8);
            Grid.SetRow(CL, 0); Grid.SetColumn(CL, 0);
            Grid.Children.Add(CL);

            _createdBox = new TextBox
            {
                Text = FormatTime(Props.Created),
                Watermark = "yyyy-MM-dd HH:mm:ss",
                FontFamily = UiTheme.MonoFont,
                IsEnabled = _support.Timestamps,
                MinHeight = 30,
                Margin = new Thickness(0, 0, 0, 8)
            };
            Grid.SetRow(_createdBox, 0); Grid.SetColumn(_createdBox, 1);
            Grid.Children.Add(_createdBox);

            var ML = UiTheme.MutedText("Изменён (mtime)", 12);
            ML.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetRow(ML, 1); Grid.SetColumn(ML, 0);
            Grid.Children.Add(ML);

            var MRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            _modifiedBox = new TextBox
            {
                Text = FormatTime(Props.Modified),
                Watermark = "yyyy-MM-dd HH:mm:ss",
                FontFamily = UiTheme.MonoFont,
                IsEnabled = _support.Timestamps,
                MinHeight = 30
            };
            Grid.SetColumn(_modifiedBox, 0);
            MRow.Children.Add(_modifiedBox);

            _nowBtn = UiTheme.Button("Сейчас", false, "Подставить текущее время UTC в «Изменён»");
            _nowBtn.Margin = new Thickness(8, 0, 0, 0);
            _nowBtn.IsEnabled = _support.Timestamps;
            _nowBtn.Click += (_, _) => _modifiedBox.Text = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            Grid.SetColumn(_nowBtn, 1);
            MRow.Children.Add(_nowBtn);
            Grid.SetRow(MRow, 1); Grid.SetColumn(MRow, 1);
            Grid.Children.Add(MRow);

            Stack.Children.Add(Grid);
            Stack.Children.Add(UiTheme.MutedText("Формат: yyyy-MM-dd HH:mm:ss (UTC). Пустое поле = «не задано» (ФС подставит значение по умолчанию).", 11, true));
            if (!_support.Timestamps)
                Stack.Children.Add(UiTheme.MutedText("Активная ФС не сохраняет временные метки — поля доступны только для просмотра.", 11, true));
            return UiTheme.CardBox(Stack);
        }

        private Control BuildXattrCard()
        {
            var Stack = new StackPanel { Spacing = 8 };
            var Header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            Header.Children.Add(UiTheme.Text("РАСШИРЕННЫЕ АТРИБУТЫ (XATTR)", 11, UiTheme.Accent, true));
            Header.Children.Add(UiTheme.MutedText("user.*, security.*, trusted.* и др.", 11));
            Stack.Children.Add(Header);

            _xattrList = new ListBox
            {
                Background = UiTheme.CardAlt,
                BorderBrush = UiTheme.Border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(3),
                MinHeight = 110,
                MaxHeight = 170,
                SelectionMode = SelectionMode.Single
            };
            _xattrList.SelectionChanged += (_, _) => OnXattrSelected();
            Stack.Children.Add(_xattrList);

            var EditGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("90,*"),
                RowDefinitions = new RowDefinitions("Auto,Auto")
            };
            var NL = UiTheme.MutedText("Имя", 12);
            NL.Margin = new Thickness(0, 0, 8, 8);
            Grid.SetRow(NL, 0); Grid.SetColumn(NL, 0);
            EditGrid.Children.Add(NL);

            var VL = UiTheme.MutedText("Значение", 12);
            VL.Margin = new Thickness(0, 0, 8, 0);
            VL.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRow(VL, 1); Grid.SetColumn(VL, 0);
            EditGrid.Children.Add(VL);

            _xattrName = new TextBox
            {
                Watermark = "имя xattr, например security.selinux",
                FontFamily = UiTheme.MonoFont,
                IsEnabled = _support.Xattrs,
                MinHeight = 30,
                Margin = new Thickness(0, 0, 0, 8)
            };
            Grid.SetRow(_xattrName, 0); Grid.SetColumn(_xattrName, 1);
            EditGrid.Children.Add(_xattrName);

            _xattrValue = new TextBox
            {
                Watermark = "текст UTF-8 или hex:00 ff ... для двоичных данных",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = UiTheme.MonoFont,
                IsEnabled = _support.Xattrs,
                MinHeight = 56,
                MaxHeight = 120
            };
            Grid.SetRow(_xattrValue, 1); Grid.SetColumn(_xattrValue, 1);
            EditGrid.Children.Add(_xattrValue);
            Stack.Children.Add(EditGrid);

            var Buttons = new WrapPanel { Orientation = Orientation.Horizontal };
            _xattrWrite = UiTheme.Button("Записать в список", false, "Добавить или обновить xattr в списке (применится кнопкой «Применить»)");
            _xattrDelete = UiTheme.Button("Удалить из списка", false);
            _xattrClear = UiTheme.Button("Очистить поля", false);
            _xattrWrite.IsEnabled = _support.Xattrs;
            _xattrDelete.IsEnabled = _support.Xattrs;
            _xattrClear.IsEnabled = _support.Xattrs;
            _xattrWrite.Margin = new Thickness(0, 0, 8, 4);
            _xattrDelete.Margin = new Thickness(0, 0, 8, 4);
            _xattrClear.Margin = new Thickness(0, 0, 8, 4);
            _xattrWrite.Click += (_, _) => XattrWriteFromFields();
            _xattrDelete.Click += (_, _) => XattrDeleteSelected();
            _xattrClear.Click += (_, _) =>
            {
                _loading = true;
                _xattrList.SelectedItem = null;
                _xattrName.Text = "";
                _xattrValue.Text = "";
                _loading = false;
            };
            Buttons.Children.Add(_xattrWrite);
            Buttons.Children.Add(_xattrDelete);
            Buttons.Children.Add(_xattrClear);
            Stack.Children.Add(Buttons);

            Stack.Children.Add(UiTheme.MutedText("Значение: обычный текст (UTF-8) или hex:… для двоичных данных. Список применяется к файлу только кнопкой «Применить» внизу окна.", 11, true));
            if (!_support.Xattrs)
            {
                Stack.Children.Add(UiTheme.MutedText(_xattrs.Count > 0
                    ? "Активная ФС не сохраняет xattr — существующие атрибуты показаны только для просмотра, редактирование отключено."
                    : "Активная ФС не сохраняет xattr — добавление и изменение отключены.", 11, true));
            }

            RefreshXattrList();
            return UiTheme.CardBox(Stack);
        }

        // ------------------------------------------------------------------ initialization hooks

        // Avalonia Initialized-like helper: called from constructor after Content is built.
        protected override void OnOpened(EventArgs E)
        {
            base.OnOpened(E);
            _applyBtn?.Focus();
        }

        // ------------------------------------------------------------------ mode

        private uint ComputeMode()
        {
            uint Mode = 0;
            foreach (var Pair in _modeBits)
                if (Pair.Value.IsChecked == true)
                    Mode |= Pair.Key;
            return Mode & 0xFFF;
        }

        private void UpdateOctal()
        {
            if (_octalText != null)
                _octalText.Text = Octal(ComputeMode());
        }

        private static string Octal(uint Mode) => "0" + Convert.ToString(Mode & 0xFFF, 8).PadLeft(3, '0');

        // ------------------------------------------------------------------ xattrs

        private void RefreshXattrList(string SelectName = null)
        {
            if (_xattrList == null) return;
            bool WasLoading = _loading;
            _loading = true;
            try
            {
                var Items = new List<ListBoxItem>();
                ListBoxItem Selected = null;
                foreach (var Pair in _xattrs.OrderBy(P => P.Key, StringComparer.Ordinal))
                {
                    var Preview = FormatXattrValue(Pair.Value, 80);
                    var Row = new Grid { ColumnDefinitions = new ColumnDefinitions("200,*"), IsHitTestVisible = false };
                    var NameText = UiTheme.Text(Pair.Key, 12, UiTheme.Cyan, true, true);
                    NameText.Margin = new Thickness(6, 0, 8, 0);
                    NameText.TextTrimming = TextTrimming.CharacterEllipsis;
                    Grid.SetColumn(NameText, 0);
                    Row.Children.Add(NameText);
                    var ValueText = UiTheme.Text(String.IsNullOrEmpty(Preview) ? "(пусто)" : Preview, 12, UiTheme.TextBrush, false, true);
                    ValueText.TextTrimming = TextTrimming.CharacterEllipsis;
                    Grid.SetColumn(ValueText, 1);
                    Row.Children.Add(ValueText);

                    var Item = new ListBoxItem { Content = Row, Tag = Pair.Key, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(6, 4) };
                    Items.Add(Item);
                    if (SelectName != null && Pair.Key == SelectName)
                        Selected = Item;
                }

                _xattrList.ItemsSource = Items;
                if (Selected != null)
                    _xattrList.SelectedItem = Selected;
                else if (SelectName != null)
                {
                    _xattrName.Text = SelectName;
                    _xattrValue.Text = _xattrs.TryGetValue(SelectName, out var Bytes) ? FormatXattrForEdit(Bytes) : "";
                }
            }
            finally
            {
                _loading = WasLoading;
            }
        }

        private void OnXattrSelected()
        {
            if (_loading) return;
            var Name = (_xattrList.SelectedItem as ListBoxItem)?.Tag as string;
            if (Name == null) return;
            _xattrName.Text = Name;
            _xattrValue.Text = _xattrs.TryGetValue(Name, out var Bytes) ? FormatXattrForEdit(Bytes) : "";
        }

        private void XattrWriteFromFields()
        {
            if (!_support.Xattrs) return;
            var Name = (_xattrName.Text ?? "").Trim();
            if (Name.Length == 0)
            {
                ShowError("Укажите имя xattr");
                _xattrName.Focus();
                return;
            }
            if (!TryParseXattrValue(_xattrValue.Text ?? "", out var Value, out var Error))
            {
                ShowError(Error);
                _xattrValue.Focus();
                return;
            }
            _xattrs[Name] = Value;
            ShowError("");
            RefreshXattrList(Name);
        }

        private void XattrDeleteSelected()
        {
            if (!_support.Xattrs) return;
            var Name = (_xattrList.SelectedItem as ListBoxItem)?.Tag as string;
            if (Name == null)
            {
                ShowError("Выберите xattr в списке для удаления");
                return;
            }
            _xattrs.Remove(Name);
            ShowError("");
            _loading = true;
            _xattrName.Text = "";
            _xattrValue.Text = "";
            _loading = false;
            RefreshXattrList();
        }

        private static string FormatXattrForEdit(byte[] Bytes)
        {
            if (Bytes == null) return "";
            if (Bytes.Length == 0) return "";
            if (TryGetPrintableText(Bytes, out var Text))
                return Text;
            return "hex:" + BitConverter.ToString(Bytes).Replace("-", " ").ToLowerInvariant();
        }

        private static string FormatXattrValue(byte[] Bytes, int MaxLength)
        {
            if (Bytes == null || Bytes.Length == 0) return "";
            string Text;
            if (TryGetPrintableText(Bytes, out var Decoded))
                Text = "\"" + Decoded.Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";
            else
                Text = "hex:" + BitConverter.ToString(Bytes).Replace("-", " ").ToLowerInvariant();
            if (Text.Length > MaxLength)
                Text = Text.Substring(0, MaxLength - 1) + "…";
            return Text;
        }

        private static bool TryGetPrintableText(byte[] Bytes, out string Text)
        {
            Text = null;
            if ((Bytes == null) || (Bytes.Length == 0))
                return false;
            try
            {
                var Decoded = new UTF8Encoding(false, true).GetString(Bytes);
                if (Decoded.Length == 0) return false;
                foreach (var C in Decoded)
                    if (Char.IsControl(C) && (C != '\n') && (C != '\r') && (C != '\t'))
                        return false;
                Text = Decoded;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryParseXattrValue(string Text, out byte[] Value, out string Error)
        {
            Error = null;
            var S = Text ?? "";
            if (S.StartsWith("hex:", StringComparison.OrdinalIgnoreCase))
            {
                var Hex = new StringBuilder();
                foreach (var C in S.Substring(4))
                {
                    if (Char.IsWhiteSpace(C) || (C == '-') || (C == ',')) continue;
                    if (!Uri.IsHexDigit(C))
                    {
                        Value = null;
                        Error = $"hex-значение содержит недопустимый символ '{C}'";
                        return false;
                    }
                    Hex.Append(C);
                }
                if ((Hex.Length % 2) != 0)
                {
                    Value = null;
                    Error = "hex-значение должно содержать чётное число hex-цифр";
                    return false;
                }
                Value = new byte[Hex.Length / 2];
                for (int i = 0; i < Value.Length; i++)
                    Value[i] = Convert.ToByte(Hex.ToString(i * 2, 2), 16);
                return true;
            }

            Value = Encoding.UTF8.GetBytes(S);
            return true;
        }

        // ------------------------------------------------------------------ apply

        private void ShowError(string Text)
        {
            if (_errorText != null)
                _errorText.Text = Text ?? "";
        }

        private static string FormatTime(DateTime Value)
        {
            if (Value == DateTime.MinValue) return "";
            var Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var Utc = (Value.Kind == DateTimeKind.Unspecified) ? DateTime.SpecifyKind(Value, DateTimeKind.Utc) : Value.ToUniversalTime();
            if (Utc <= Epoch.AddSeconds(1)) return "";
            return Utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private static bool TryParseTime(string Text, string Label, out DateTime Value, out string Error)
        {
            Error = null;
            Value = DateTime.MinValue;
            var S = (Text ?? "").Trim();
            if (S.Length == 0) return true;
            if (!DateTime.TryParseExact(S, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out Value) &&
                !DateTime.TryParse(S, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out Value))
            {
                Error = $"{Label}: неверный формат даты/времени (ожидается yyyy-MM-dd HH:mm:ss UTC)";
                return false;
            }
            Value = DateTime.SpecifyKind(Value, DateTimeKind.Utc);
            return true;
        }

        private async Task ApplyAsync()
        {
            if (_applying) return;
            ShowError("");

            if (!UInt32.TryParse((_uidBox.Text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var Uid))
            {
                ShowError("UID должен быть целым неотрицательным числом");
                if (_support.Owner) _uidBox.Focus();
                return;
            }
            if (!UInt32.TryParse((_gidBox.Text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var Gid))
            {
                ShowError("GID должен быть целым неотрицательным числом");
                if (_support.Owner) _gidBox.Focus();
                return;
            }
            if (!TryParseTime(_createdBox.Text, "Создан", out var Created, out var TimeError) ||
                !TryParseTime(_modifiedBox.Text, "Изменён", out var Modified, out TimeError))
            {
                ShowError(TimeError);
                return;
            }

            var Update = new FsItemProperties
            {
                Path = _fsPath,
                Mode = ComputeMode(),
                User = Uid,
                Group = Gid,
                Created = _support.Timestamps ? Created : DateTime.MinValue,
                Modified = _support.Timestamps ? Modified : DateTime.MinValue,
                Xattrs = _xattrs.ToDictionary(P => P.Key, P => (byte[])P.Value.Clone(), StringComparer.Ordinal)
            };

            // Disabled features must not overwrite what the FS cannot persist / expose:
            // read the current values again for unsupported fields and carry them over.
            _applying = true;
            _applyBtn.IsEnabled = false;
            try
            {
                var Current = await System.Threading.Tasks.Task.Run(() => W.GetFsItemProperties(_fsPath));
                if (Current.Success)
                {
                    Update.Mode = _support.PosixMode ? ComputeMode() : Current.Value.Mode;
                    Update.User = _support.Owner ? Uid : Current.Value.User;
                    Update.Group = _support.Owner ? Gid : Current.Value.Group;
                    Update.Created = _support.Timestamps ? Created : Current.Value.Created;
                    Update.Modified = _support.Timestamps ? Modified : Current.Value.Modified;
                    if (!_support.Xattrs)
                        Update.Xattrs = Current.Value.Xattrs;
                }

                var Res = await _host.RunWorkspaceAsync("Применение свойств файла…", () => W.SetFsItemProperties(_fsPath, Update));
                if (Res.Success)
                {
                    Close();
                    return;
                }
                ShowError(Res.Error);
            }
            finally
            {
                _applying = false;
                if (_applyBtn != null) _applyBtn.IsEnabled = true;
            }
        }
    }
}
