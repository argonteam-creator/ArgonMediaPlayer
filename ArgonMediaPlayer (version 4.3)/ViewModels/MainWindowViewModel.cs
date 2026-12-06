using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Windows.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using NAudio.Wave;
using ArgonMediaPlayer.Models;

namespace ArgonMediaPlayer.ViewModels;

public sealed class MainWindowViewModel : ViewModelBase, IDisposable
{
    private static readonly string[] SupportedExtensions =
        { ".mp3", ".wav", ".flac", ".m4a", ".aac" };

    private readonly DispatcherTimer _playbackTimer;
    private readonly Random _random = new();
    private readonly float[] _equalizerBands = new float[EqualizerSampleProvider.BandCount];

    private AudioFileReader? _audioFile;
    private WaveOut? _outputDevice;
    private EqualizerSampleProvider? _equalizer;
    private Bitmap? _albumCover;
    private Track? _selectedTrack;
    private string _songName = "Пока ничего не играет";
    private string _artist = "Добавьте аудиофайл или папку с музыкой";
    private string _currentTime = "0:00";
    private string _totalTime = "0:00";
    private string _statusMessage = "Перетащите аудиофайл в окно или откройте его с помощью кнопки выше.";
    private string _playbackStateText = "ГОТОВ К ВОСПРОИЗВЕДЕНИЮ";
    private double _sliderValue;
    private double _volume = 80;
    private bool _isSliderDragging;
    private bool _isRepeatEnabled;
    private bool _isShuffleEnabled;
    private bool _isEqualizerEnabled = true;
    private bool _isHandlingTrackEnd;
    private bool _wasPlaying;
    private bool _isDisposed;
    private string? _currentFolder;
    private int _currentTrackIndex = -1;
    private int[] _shuffleOrder = Array.Empty<int>();
    private int _shuffleIndex;

    public MainWindowViewModel()
    {
        Playlist = new ObservableCollection<Track>();
        Playlist.CollectionChanged += OnPlaylistChanged;

        PlayCommand = new RelayCommand(Play, () => _audioFile is not null);
        PauseCommand = new RelayCommand(Pause, () => _outputDevice?.PlaybackState == PlaybackState.Playing);
        StopCommand = new RelayCommand(Stop, () => _audioFile is not null);
        PreviousTrackCommand = new RelayCommand(PlayPreviousTrack, () => CanPlayPrevious);
        NextTrackCommand = new RelayCommand(PlayNextTrack, () => CanPlayNext);
        ToggleRepeatCommand = new RelayCommand(() => IsRepeatEnabled = !IsRepeatEnabled);
        ToggleShuffleCommand = new RelayCommand(() => IsShuffleEnabled = !IsShuffleEnabled);
        ResetEqualizerCommand = new RelayCommand(ResetEqualizer);

        _playbackTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _playbackTimer.Tick += OnPlaybackTimerTick;

        AlbumCover = LoadDefaultCover();
    }

    public ObservableCollection<Track> Playlist { get; }

    public string PlaylistCountText
    {
        get
        {
            int count = Playlist.Count;
            int lastTwo = count % 100;
            int last = count % 10;
            string noun = lastTwo is >= 11 and <= 14
                ? "треков"
                : last switch
                {
                    1 => "трек",
                    2 or 3 or 4 => "трека",
                    _ => "треков"
                };
            return count == 0 ? "Нет треков" : $"{count} {noun}";
        }
    }

    public bool HasPlaylist => Playlist.Count > 0;

    public string SongName
    {
        get => _songName;
        private set => SetProperty(ref _songName, value);
    }

    public string Artist
    {
        get => _artist;
        private set => SetProperty(ref _artist, value);
    }

    public Bitmap? AlbumCover
    {
        get => _albumCover;
        private set
        {
            if (ReferenceEquals(_albumCover, value))
                return;

            Bitmap? previous = _albumCover;
            _albumCover = value;
            OnPropertyChanged();

            // Let Avalonia apply the new Image.Source before releasing the old bitmap.
            if (previous is not null)
                Dispatcher.UIThread.Post(previous.Dispose, DispatcherPriority.Background);
        }
    }

    public Track? SelectedTrack
    {
        get => _selectedTrack;
        set
        {
            if (!SetProperty(ref _selectedTrack, value) || value is null)
                return;

            int index = Playlist.IndexOf(value);
            if (index >= 0 && index != _currentTrackIndex)
                LoadTrack(value.Path);
        }
    }

    public double SliderValue
    {
        get => _sliderValue;
        set => SetProperty(ref _sliderValue, double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 0);
    }

    public string CurrentTime
    {
        get => _currentTime;
        private set => SetProperty(ref _currentTime, value);
    }

    public string TotalTime
    {
        get => _totalTime;
        private set => SetProperty(ref _totalTime, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string PlaybackStateText
    {
        get => _playbackStateText;
        private set => SetProperty(ref _playbackStateText, value);
    }

    public bool IsPlaying => _outputDevice?.PlaybackState == PlaybackState.Playing;

    public string VolumeText => $"{Volume:0}%";

    public double Volume
    {
        get => _volume;
        set
        {
            double safeValue = double.IsFinite(value) ? Math.Clamp(value, 0, 100) : _volume;
            if (SetProperty(ref _volume, safeValue))
            {
                OnPropertyChanged(nameof(VolumeText));
                if (_outputDevice is not null)
                    _outputDevice.Volume = (float)(safeValue / 100.0);
            }
        }
    }

    public bool IsRepeatEnabled
    {
        get => _isRepeatEnabled;
        set => SetProperty(ref _isRepeatEnabled, value);
    }

    public bool IsShuffleEnabled
    {
        get => _isShuffleEnabled;
        set
        {
            if (!SetProperty(ref _isShuffleEnabled, value))
                return;

            if (value)
                GenerateShuffleOrder();
            else
            {
                _shuffleOrder = Array.Empty<int>();
                _shuffleIndex = 0;
            }

            UpdateNavigationCommands();
        }
    }

    public bool IsEqualizerEnabled
    {
        get => _isEqualizerEnabled;
        set
        {
            if (SetProperty(ref _isEqualizerEnabled, value) && _equalizer is not null)
                _equalizer.IsEnabled = value;
        }
    }

    public double Band1 { get => _equalizerBands[0]; set => SetBand(0, (float)value); }
    public double Band2 { get => _equalizerBands[1]; set => SetBand(1, (float)value); }
    public double Band3 { get => _equalizerBands[2]; set => SetBand(2, (float)value); }
    public double Band4 { get => _equalizerBands[3]; set => SetBand(3, (float)value); }
    public double Band5 { get => _equalizerBands[4]; set => SetBand(4, (float)value); }
    public double Band6 { get => _equalizerBands[5]; set => SetBand(5, (float)value); }

    public string Band1Text => FormatGain(_equalizerBands[0]);
    public string Band2Text => FormatGain(_equalizerBands[1]);
    public string Band3Text => FormatGain(_equalizerBands[2]);
    public string Band4Text => FormatGain(_equalizerBands[3]);
    public string Band5Text => FormatGain(_equalizerBands[4]);
    public string Band6Text => FormatGain(_equalizerBands[5]);

    public bool CanPlayPrevious
    {
        get
        {
            if (Playlist.Count < 2 || _currentTrackIndex < 0)
                return false;
            return IsShuffleEnabled ? _shuffleIndex > 0 : _currentTrackIndex > 0;
        }
    }

    public bool CanPlayNext
    {
        get
        {
            if (Playlist.Count < 2 || _currentTrackIndex < 0)
                return false;
            return IsShuffleEnabled
                ? _shuffleIndex < _shuffleOrder.Length - 1
                : _currentTrackIndex < Playlist.Count - 1;
        }
    }

    public ICommand PlayCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand PreviousTrackCommand { get; }
    public ICommand NextTrackCommand { get; }
    public ICommand ToggleRepeatCommand { get; }
    public ICommand ToggleShuffleCommand { get; }
    public ICommand ResetEqualizerCommand { get; }

    public void LoadTrack(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            StatusMessage = "Файл не найден или недоступен.";
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось открыть путь: {ex.Message}";
            return;
        }

        string extension = Path.GetExtension(fullPath);
        if (!SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            StatusMessage = $"Формат {extension} не поддерживается. Используйте MP3, WAV, FLAC, M4A или AAC.";
            return;
        }

        string folder = Path.GetDirectoryName(fullPath) ?? string.Empty;
        if (!string.Equals(_currentFolder, folder, StringComparison.OrdinalIgnoreCase))
        {
            bool playlistLoaded = LoadPlaylistFromFolder(folder);
            _currentFolder = folder;
            if (!playlistLoaded)
            {
                Playlist.Clear();
                _currentTrackIndex = -1;
                _selectedTrack = null;
                OnPropertyChanged(nameof(SelectedTrack));
                OnPropertyChanged(nameof(PlaylistCountText));
                OnPropertyChanged(nameof(HasPlaylist));
            }
        }

        int trackIndex = FindTrackIndex(fullPath);
        if (trackIndex < 0)
        {
            Playlist.Add(CreateTrack(fullPath));
            trackIndex = Playlist.Count - 1;
        }

        AudioFileReader? newReader = null;
        WaveOut? newOutput = null;
        EqualizerSampleProvider? newEqualizer = null;

        try
        {
            newReader = new AudioFileReader(fullPath);
            AudioFileReader activeReader = newReader;
            newEqualizer = new EqualizerSampleProvider(activeReader, _equalizerBands);
            EqualizerSampleProvider activeEqualizer = newEqualizer;
            activeEqualizer.IsEnabled = IsEqualizerEnabled;

            ReleasePlaybackResources();

            newOutput = new WaveOut();
            newOutput.PlaybackStopped += OnPlaybackStopped;
            newOutput.Init(activeEqualizer);
            newOutput.Volume = (float)(Volume / 100.0);

            _audioFile = activeReader;
            _equalizer = activeEqualizer;
            _outputDevice = newOutput;
            newReader = null;
            newEqualizer = null;
            newOutput = null;

            _currentTrackIndex = trackIndex;
            if (IsShuffleEnabled)
            {
                if (_shuffleOrder.Length != Playlist.Count)
                    GenerateShuffleOrder();
                int shufflePosition = Array.IndexOf(_shuffleOrder, _currentTrackIndex);
                if (shufflePosition >= 0)
                    _shuffleIndex = shufflePosition;
            }
            SetCurrentTrack(Playlist[_currentTrackIndex]);

            Track currentTrack = Playlist[_currentTrackIndex];
            currentTrack.Duration = activeReader.TotalTime;
            SongName = currentTrack.Title;
            Artist = currentTrack.Artist;
            AlbumCover = LoadAlbumCover(fullPath);
            TotalTime = FormatTime(activeReader.TotalTime);
            CurrentTime = "0:00";
            SliderValue = 0;
            _isHandlingTrackEnd = false;
            StatusMessage = $"Добавлен трек: {currentTrack.Title}";

            UpdateNavigationCommands();
            Play();
        }
        catch (Exception ex)
        {
            if (newOutput is not null)
            {
                newOutput.PlaybackStopped -= OnPlaybackStopped;
                newOutput.Dispose();
            }
            newReader?.Dispose();
            StatusMessage = $"Не удалось воспроизвести файл: {ex.Message}";
            PlaybackStateText = "ОШИБКА ВОСПРОИЗВЕДЕНИЯ";
            UpdateCommandStates();
        }
    }

    public void LoadFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            StatusMessage = "Указанная папка не найдена.";
            return;
        }

        try
        {
            string normalizedFolder = Path.GetFullPath(folderPath);
            if (!LoadPlaylistFromFolder(normalizedFolder))
                return;

            _currentFolder = normalizedFolder;
            LoadTrack(Playlist[0].Path);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось прочитать папку: {ex.Message}";
        }
    }

    public void SetBand(int index, float value)
    {
        if ((uint)index >= EqualizerSampleProvider.BandCount)
            return;

        if (!float.IsFinite(value))
            return;

        float safeValue = Math.Clamp(value, -12f, 12f);
        if (Math.Abs(_equalizerBands[index] - safeValue) < 0.001f)
            return;

        _equalizerBands[index] = safeValue;
        _equalizer?.SetGain(index, safeValue);
        OnPropertyChanged($"Band{index + 1}");
        OnPropertyChanged($"Band{index + 1}Text");
    }

    public void ResetEqualizer()
    {
        for (int i = 0; i < _equalizerBands.Length; i++)
            SetBand(i, 0f);
    }

    public void OnSliderDragStarted() => _isSliderDragging = true;

    public void OnSliderDragCompleted()
    {
        try
        {
            if (_audioFile is not null)
            {
                double ratio = Math.Clamp(SliderValue / 100.0, 0, 1);
                TimeSpan target = TimeSpan.FromTicks((long)(_audioFile.TotalTime.Ticks * ratio));
                _audioFile.CurrentTime = target;
                CurrentTime = FormatTime(target);
                _isHandlingTrackEnd = false;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось переместиться по дорожке: {ex.Message}";
        }
        finally
        {
            _isSliderDragging = false;
        }
    }

    public void ReportError(string message)
    {
        StatusMessage = message;
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _playbackTimer.Stop();
        _playbackTimer.Tick -= OnPlaybackTimerTick;
        ReleasePlaybackResources();
        AlbumCover = null;
        Playlist.CollectionChanged -= OnPlaylistChanged;
    }

    private void Play()
    {
        if (_outputDevice is null || _audioFile is null)
        {
            StatusMessage = "Сначала выберите аудиофайл или папку.";
            return;
        }

        if (_outputDevice.PlaybackState == PlaybackState.Playing)
            return;

        if (_outputDevice.PlaybackState == PlaybackState.Stopped && _audioFile.CurrentTime >= _audioFile.TotalTime)
            _audioFile.CurrentTime = TimeSpan.Zero;

        _isHandlingTrackEnd = false;
        try
        {
            _wasPlaying = true;
            _outputDevice.Play();
            _playbackTimer.Start();
            PlaybackStateText = "ВОСПРОИЗВОДИТСЯ";
            StatusMessage = $"Сейчас играет: {SongName}";
        }
        catch (Exception ex)
        {
            _wasPlaying = false;
            _playbackTimer.Stop();
            PlaybackStateText = "ОШИБКА ВОСПРОИЗВЕДЕНИЯ";
            StatusMessage = $"Не удалось запустить воспроизведение: {ex.Message}";
        }
        UpdateCommandStates();
    }

    private void Pause()
    {
        if (_outputDevice?.PlaybackState != PlaybackState.Playing)
            return;

        _wasPlaying = false;
        try
        {
            _outputDevice.Pause();
            _playbackTimer.Stop();
            PlaybackStateText = "ПАУЗА";
            StatusMessage = "Воспроизведение приостановлено.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось приостановить воспроизведение: {ex.Message}";
            PlaybackStateText = "ОШИБКА АУДИОУСТРОЙСТВА";
            _playbackTimer.Stop();
        }
        UpdateCommandStates();
    }

    private void Stop()
    {
        _wasPlaying = false;
        _playbackTimer.Stop();
        string? errorMessage = null;

        try
        {
            _outputDevice?.Stop();
            if (_audioFile is not null)
                _audioFile.CurrentTime = TimeSpan.Zero;
        }
        catch (Exception ex)
        {
            errorMessage = $"Ошибка остановки воспроизведения: {ex.Message}";
        }

        SliderValue = 0;
        CurrentTime = "0:00";
        _isHandlingTrackEnd = false;
        PlaybackStateText = errorMessage is null ? "ОСТАНОВЛЕНО" : "ОШИБКА АУДИОУСТРОЙСТВА";
        StatusMessage = errorMessage ?? "Воспроизведение остановлено.";
        UpdateCommandStates();
    }

    private void PlayPreviousTrack()
    {
        if (!CanPlayPrevious)
            return;

        int targetIndex;
        if (IsShuffleEnabled)
        {
            _shuffleIndex--;
            targetIndex = _shuffleOrder[_shuffleIndex];
        }
        else
        {
            targetIndex = _currentTrackIndex - 1;
        }

        LoadTrack(Playlist[targetIndex].Path);
    }

    private void PlayNextTrack()
    {
        if (!CanPlayNext)
            return;

        int targetIndex;
        if (IsShuffleEnabled)
        {
            _shuffleIndex++;
            targetIndex = _shuffleOrder[_shuffleIndex];
        }
        else
        {
            targetIndex = _currentTrackIndex + 1;
        }

        LoadTrack(Playlist[targetIndex].Path);
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_isDisposed)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_isDisposed || !ReferenceEquals(sender, _outputDevice))
                return;

            if (e.Exception is not null)
            {
                _wasPlaying = false;
                _playbackTimer.Stop();
                PlaybackStateText = "ОШИБКА ВОСПРОИЗВЕДЕНИЯ";
                StatusMessage = $"Ошибка аудиоустройства: {e.Exception.Message}";
                UpdateCommandStates();
                return;
            }

            if (_wasPlaying && !_isHandlingTrackEnd && _audioFile is not null &&
                _audioFile.CurrentTime > TimeSpan.Zero &&
                _audioFile.TotalTime > TimeSpan.Zero &&
                _audioFile.CurrentTime >= _audioFile.TotalTime - TimeSpan.FromMilliseconds(300))
            {
                _isHandlingTrackEnd = true;
                HandleTrackEnded();
            }
            else if (_wasPlaying)
            {
                // The device stopped unexpectedly without reporting an exception.
                _wasPlaying = false;
                _playbackTimer.Stop();
                PlaybackStateText = "ОСТАНОВЛЕНО";
                StatusMessage = "Воспроизведение остановлено аудиоустройством.";
                UpdateCommandStates();
            }
        });
    }

    private void OnPlaybackTimerTick(object? sender, EventArgs e)
    {
        if (_audioFile is null || _outputDevice is null || _isSliderDragging || !_wasPlaying)
            return;

        TimeSpan current = _audioFile.CurrentTime;
        TimeSpan total = _audioFile.TotalTime;
        bool isPlaying = _outputDevice.PlaybackState == PlaybackState.Playing;

        if (isPlaying)
        {
            CurrentTime = FormatTime(current);
            TotalTime = FormatTime(total);
            if (total > TimeSpan.Zero)
                SliderValue = Math.Clamp(current.TotalSeconds / total.TotalSeconds * 100.0, 0, 100);
        }

    }

    private void HandleTrackEnded()
    {
        if (_audioFile is null || _outputDevice is null)
            return;

        if (IsRepeatEnabled)
        {
            try
            {
                _wasPlaying = false;
                if (_outputDevice.PlaybackState != PlaybackState.Stopped)
                    _outputDevice.Stop();

                _audioFile.CurrentTime = TimeSpan.Zero;
                SliderValue = 0;
                CurrentTime = "0:00";
                _isHandlingTrackEnd = false;
                _wasPlaying = true;
                _outputDevice.Play();
                _playbackTimer.Start();
                PlaybackStateText = "ВОСПРОИЗВОДИТСЯ";
                StatusMessage = $"Повтор: {SongName}";
            }
            catch (Exception ex)
            {
                _wasPlaying = false;
                _playbackTimer.Stop();
                PlaybackStateText = "ОШИБКА ВОСПРОИЗВЕДЕНИЯ";
                StatusMessage = $"Не удалось повторить трек: {ex.Message}";
            }
            UpdateCommandStates();
            return;
        }

        if (CanPlayNext)
        {
            PlayNextTrack();
            return;
        }

        _wasPlaying = false;
        _playbackTimer.Stop();
        _outputDevice.Stop();
        _audioFile.CurrentTime = TimeSpan.Zero;
        SliderValue = 0;
        CurrentTime = "0:00";
        PlaybackStateText = "ВОСПРОИЗВЕДЕНИЕ ЗАВЕРШЕНО";
        StatusMessage = "Последний трек завершён.";
        UpdateCommandStates();
    }

    private void GenerateShuffleOrder()
    {
        if (Playlist.Count == 0)
        {
            _shuffleOrder = Array.Empty<int>();
            _shuffleIndex = 0;
            return;
        }

        var remaining = Enumerable.Range(0, Playlist.Count)
            .Where(index => index != _currentTrackIndex)
            .ToList();

        for (int i = remaining.Count - 1; i > 0; i--)
        {
            int j = _random.Next(i + 1);
            (remaining[i], remaining[j]) = (remaining[j], remaining[i]);
        }

        if (_currentTrackIndex >= 0 && _currentTrackIndex < Playlist.Count)
        {
            _shuffleOrder = new[] { _currentTrackIndex }.Concat(remaining).ToArray();
            _shuffleIndex = 0;
        }
        else
        {
            _shuffleOrder = remaining.ToArray();
            _shuffleIndex = 0;
        }
    }

    private bool LoadPlaylistFromFolder(string folderPath)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(folderPath)
                .Where(path => SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                .OrderBy(path => Path.GetFileName(path), StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не удалось прочитать список файлов: {ex.Message}";
            return false;
        }

        if (files.Length == 0)
        {
            StatusMessage = "В выбранной папке не найдено поддерживаемых аудиофайлов.";
            return false;
        }

        Playlist.Clear();
        _currentTrackIndex = -1;
        _selectedTrack = null;
        OnPropertyChanged(nameof(SelectedTrack));

        foreach (string file in files)
            Playlist.Add(CreateTrack(file));

        if (IsShuffleEnabled)
            GenerateShuffleOrder();

        OnPropertyChanged(nameof(PlaylistCountText));
        OnPropertyChanged(nameof(HasPlaylist));
        UpdateNavigationCommands();
        return true;
    }

    private static Track CreateTrack(string path)
    {
        var track = new Track
        {
            Path = path,
            Title = Path.GetFileNameWithoutExtension(path),
            Artist = "Неизвестный исполнитель"
        };

        try
        {
            using TagLib.File tagFile = TagLib.File.Create(path);
            if (!string.IsNullOrWhiteSpace(tagFile.Tag.Title))
                track.Title = tagFile.Tag.Title;
            if (!string.IsNullOrWhiteSpace(tagFile.Tag.FirstPerformer))
                track.Artist = tagFile.Tag.FirstPerformer;
            track.Duration = tagFile.Properties.Duration;
        }
        catch
        {
            // Некоторые аудиофайлы не содержат читаемых тегов. Имя файла остаётся названием трека.
        }

        return track;
    }

    private Bitmap LoadAlbumCover(string path)
    {
        try
        {
            using TagLib.File tagFile = TagLib.File.Create(path);
            if (tagFile.Tag.Pictures.Length > 0)
            {
                byte[] imageBytes = tagFile.Tag.Pictures[0].Data.Data;
                using var stream = new MemoryStream(imageBytes, writable: false);
                // The UI displays artwork at roughly 270 px, so decoding at 600 px
                // preserves sharpness on high-DPI screens without retaining huge images.
                return Bitmap.DecodeToWidth(stream, 600);
            }
        }
        catch
        {
            // При отсутствии/ошибке обложки используем встроенную стандартную.
        }

        return LoadDefaultCover();
    }

    private static Bitmap LoadDefaultCover()
    {
        using Stream stream = AssetLoader.Open(
            new Uri("avares://ArgonMediaPlayer/Assets/album-cover-default.jpg"));
        return Bitmap.DecodeToWidth(stream, 600);
    }

    private void SetCurrentTrack(Track currentTrack)
    {
        foreach (Track track in Playlist)
            track.IsCurrent = ReferenceEquals(track, currentTrack);

        _selectedTrack = currentTrack;
        OnPropertyChanged(nameof(SelectedTrack));
    }

    private int FindTrackIndex(string path)
    {
        for (int i = 0; i < Playlist.Count; i++)
        {
            if (string.Equals(Path.GetFullPath(Playlist[i].Path), path, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    private void UpdateNavigationCommands()
    {
        OnPropertyChanged(nameof(CanPlayPrevious));
        OnPropertyChanged(nameof(CanPlayNext));
        (PreviousTrackCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (NextTrackCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void UpdateCommandStates()
    {
        (PlayCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (PauseCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (StopCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void OnPlaylistChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(PlaylistCountText));
        OnPropertyChanged(nameof(HasPlaylist));
        UpdateNavigationCommands();
    }

    private void ReleasePlaybackResources()
    {
        _wasPlaying = false;
        _playbackTimer.Stop();

        WaveOut? output = _outputDevice;
        _outputDevice = null;
        if (output is not null)
        {
            output.PlaybackStopped -= OnPlaybackStopped;
            try
            {
                output.Stop();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Ошибка остановки аудиоустройства: {ex}");
            }

            try
            {
                output.Dispose();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Ошибка освобождения аудиоустройства: {ex}");
            }
        }

        AudioFileReader? reader = _audioFile;
        _audioFile = null;
        _equalizer = null;
        try
        {
            reader?.Dispose();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Ошибка освобождения аудиофайла: {ex}");
        }

        _isHandlingTrackEnd = false;
        UpdateCommandStates();
    }

    private static string FormatGain(float gain)
        => $"{gain:+0.0;-0.0;0.0} dB";

    private static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
            time = TimeSpan.Zero;

        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }
}
