using System.IO;
using System.Windows;
using System.Windows.Input;

namespace GMZOpt.Views;

public partial class OnboardingView : Window
{
    public bool ApplyRecommendedSelected { get; private set; }

    public OnboardingView()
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

    private void ConsentCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (ApplyRecommendedButton is null || CustomizeButton is null)
        {
            return;
        }

        bool consented = ConsentCheckBox.IsChecked == true;
        ApplyRecommendedButton.IsEnabled = consented;
        CustomizeButton.IsEnabled = consented;
    }

    private void CustomizeButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyRecommendedSelected = false;
        DialogResult = true;
        Close();
    }

    private void ApplyRecommendedButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyRecommendedSelected = true;
        DialogResult = true;
        Close();
    }
}

