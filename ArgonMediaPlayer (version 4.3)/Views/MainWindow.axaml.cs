using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using ArgonMediaPlayer.ViewModels;

namespace ArgonMediaPlayer.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;
    private EqualizerWindow? _equalizerWindow;

    public MainWindow()
    {
        InitializeComponent();
        DragDrop.SetAllowDrop(this, true);

        Closed += (_, _) =>
        {
            _equalizerWindow?.Close();
            _equalizerWindow = null;
            ViewModel?.Dispose();
        };
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var items = e.DataTransfer?.TryGetFiles();
        if (items is null)
            return;

        foreach (var item in items)
        {
            if (!item.Path.IsFile)
                continue;

            string? path = item.Path.LocalPath;
            if (string.IsNullOrWhiteSpace(path))
                continue;

            if (System.IO.Directory.Exists(path))
                ViewModel?.LoadFolder(path);
            else if (System.IO.File.Exists(path))
                ViewModel?.LoadTrack(path);
            break;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var items = e.DataTransfer?.TryGetFiles();
        e.DragEffects = items?.Any() == true ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void Slider_OnThumbDragStarted(object? sender, VectorEventArgs e)
        => ViewModel?.OnSliderDragStarted();

    private void Slider_OnThumbDragCompleted(object? sender, VectorEventArgs e)
        => ViewModel?.OnSliderDragCompleted();

    private async void OnOpenFileClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Открыть аудиофайл",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Аудиофайлы")
                    {
                        Patterns = new[] { "*.mp3", "*.wav", "*.flac", "*.m4a", "*.aac" }
                    }
                }
            });

            if (files.Count > 0)
                ViewModel?.LoadTrack(files[0].Path.LocalPath);
        }
        catch (Exception ex)
        {
            ViewModel?.ReportError($"Не удалось открыть диалог выбора файла: {ex.Message}");
        }
    }

    private async void OnOpenFolderClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Выбрать папку с музыкой",
                AllowMultiple = false
            });

            if (folders.Count > 0)
                ViewModel?.LoadFolder(folders[0].Path.LocalPath);
        }
        catch (Exception ex)
        {
            ViewModel?.ReportError($"Не удалось открыть диалог выбора папки: {ex.Message}");
        }
    }

    private void OnEqualizerButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_equalizerWindow is null || !_equalizerWindow.IsVisible)
        {
            _equalizerWindow = new EqualizerWindow
            {
                DataContext = DataContext
            };
            _equalizerWindow.Closed += (_, _) => _equalizerWindow = null;
            _equalizerWindow.Show(this);
        }
        else
        {
            _equalizerWindow.Activate();
        }
    }
}
