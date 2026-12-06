using Avalonia.Controls;

namespace ArgonMediaPlayer.Views;

public partial class EqualizerWindow : Window
{
    public EqualizerWindow()
    {
        InitializeComponent();
    }

    private void CloseButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => Close();
}
