using System.IO;
using System.Windows;
using System.Windows.Input;

namespace GMZOpt.Views;

public partial class RestoreConfirmDialog : Window
{
    public bool WipeLocalAppDataSelected { get; private set; }

    public RestoreConfirmDialog()
    {
        InitializeComponent();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        WipeLocalAppDataSelected = WipeDataCheckBox.IsChecked == true;
        DialogResult = true;
        Close();
    }
}

