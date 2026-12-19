using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using System;
using System.Threading.Tasks;

namespace NyaImageTool.Gui
{
    /// <summary>Small modal prompt/confirm dialogs built in code (Avalonia has no built-in input box).</summary>
    internal static class Dialogs
    {
        /// <summary>Returns entered text (may be empty) or null when cancelled.</summary>
        public static async Task<string> PromptAsync(Window Owner, string Title, string Label, string Initial = "")
        {
            var Box = new TextBox
            {
                Text = Initial ?? "",
                Watermark = Label,
                FontSize = 14,
                MinHeight = 34
            };
            var Ok = UiTheme.Button("OK", true);
            var Cancel = UiTheme.Button("Отмена");
            string Result = null;

            var Buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8
            };
            Buttons.Children.Add(Cancel);
            Buttons.Children.Add(Ok);

            var Content = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
            Content.Children.Add(UiTheme.Text(Title, 16, UiTheme.TextBrush, true));
            Content.Children.Add(UiTheme.MutedText(Label, 12, true));
            Content.Children.Add(Box);
            Content.Children.Add(Buttons);

            var Dialog = new Window
            {
                Title = Title,
                Width = 480,
                SizeToContent = SizeToContent.Height,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = UiTheme.Bg,
                Content = Content
            };

            Ok.Click += (_, _) => { Result = (Box.Text ?? "").Trim(); Dialog.Close(); };
            Cancel.Click += (_, _) => Dialog.Close();
            Box.KeyDown += (_, E) =>
            {
                if (E.Key == Key.Enter) { Result = (Box.Text ?? "").Trim(); Dialog.Close(); }
                else if (E.Key == Key.Escape) Dialog.Close();
            };
            Dialog.Opened += (_, _) =>
            {
                Box.Focus();
                Box.SelectAll();
            };

            await Dialog.ShowDialog(Owner);
            return Result;
        }

        public static async Task<bool> ConfirmAsync(Window Owner, string Title, string Message, string OkText = "Да", string CancelText = "Отмена")
        {
            bool Result = false;
            var Ok = UiTheme.Button(OkText, true);
            var Cancel = UiTheme.Button(CancelText);
            var Buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8
            };
            Buttons.Children.Add(Cancel);
            Buttons.Children.Add(Ok);

            var Content = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
            Content.Children.Add(UiTheme.Text(Title, 16, UiTheme.TextBrush, true));
            Content.Children.Add(UiTheme.Text(Message, 13, UiTheme.TextBrush, false, false, true));
            Content.Children.Add(Buttons);

            var Dialog = new Window
            {
                Title = Title,
                Width = 500,
                SizeToContent = SizeToContent.Height,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = UiTheme.Bg,
                Content = Content
            };
            Ok.Click += (_, _) => { Result = true; Dialog.Close(); };
            Cancel.Click += (_, _) => Dialog.Close();
            Dialog.KeyDown += (_, E) =>
            {
                if (E.Key == Key.Enter) { Result = true; Dialog.Close(); }
                else if (E.Key == Key.Escape) Dialog.Close();
            };
            await Dialog.ShowDialog(Owner);
            return Result;
        }
    }
}
