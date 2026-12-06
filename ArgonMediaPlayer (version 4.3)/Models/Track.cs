using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ArgonMediaPlayer.Models;

public sealed class Track : ObservableObject
{
    private bool _isCurrent;
    private TimeSpan _duration;

    public string Path { get; init; } = string.Empty;
    public string Title { get; set; } = "Без названия";
    public string Artist { get; set; } = "Неизвестный исполнитель";

    public TimeSpan Duration
    {
        get => _duration;
        set
        {
            if (SetProperty(ref _duration, value))
                OnPropertyChanged(nameof(DurationFormatted));
        }
    }

    public string DurationFormatted => FormatDuration(Duration);

    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetProperty(ref _isCurrent, value);
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
            duration = TimeSpan.Zero;

        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{(int)duration.TotalMinutes}:{duration.Seconds:00}";
    }
}
