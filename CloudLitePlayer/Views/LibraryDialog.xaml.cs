using System.Windows;
using System.Windows.Input;

namespace CloudLitePlayer.Views;

// Name entry and destructive confirmations share the player's theme, Escape and owner focus.
public partial class LibraryDialog : Window
{
    public LibraryDialog(Window owner, string title, string prompt, string action, string? name = null)
    {
        InitializeComponent();
        Owner = owner;
        Title = title;
        HeaderTitle.Text = title;
        Prompt.Text = prompt;
        Accept.Content = action;
        if (name is null)
        {
            InputBorder.Visibility = Visibility.Collapsed;
            Loaded += (_, _) => CancelButton.Focus();
        }
        else
        {
            Accept.IsDefault = true;
            NameBox.Text = name;
            Accept.IsEnabled = name.Trim().Length > 0;
            NameBox.TextChanged += (_, _) => Accept.IsEnabled = NameBox.Text.Trim().Length > 0;
            Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
        }
    }

    public string PlaylistName => NameBox.Text.Trim();
    private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
