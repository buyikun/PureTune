using System;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace CloudLitePlayer.Services;

/// <summary>Windows 系统媒体会话（SMTC）：让 DeskBar / 系统媒体控件能识别并控制 PureTune。</summary>
public sealed class SmtcService : IDisposable
{
    private readonly MediaPlayer _mediaPlayer = new();
    private readonly SystemMediaTransportControls _smtc;

    public event Action? PlayRequested;
    public event Action? PauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;

    public SmtcService()
    {
        _smtc = _mediaPlayer.SystemMediaTransportControls;
        _smtc.IsEnabled = true;
        _smtc.IsPlayEnabled = true;
        _smtc.IsPauseEnabled = true;
        _smtc.IsNextEnabled = true;
        _smtc.IsPreviousEnabled = true;
        _smtc.ButtonPressed += OnButtonPressed;
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        switch (args.Button)
        {
            case SystemMediaTransportControlsButton.Play: PlayRequested?.Invoke(); break;
            case SystemMediaTransportControlsButton.Pause: PauseRequested?.Invoke(); break;
            case SystemMediaTransportControlsButton.Next: NextRequested?.Invoke(); break;
            case SystemMediaTransportControlsButton.Previous: PreviousRequested?.Invoke(); break;
        }
    }

    public void UpdateTrack(string title, string artist, string album, string? coverUrl)
    {
        try
        {
            var updater = _smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Title = title ?? string.Empty;
            updater.MusicProperties.Artist = artist ?? string.Empty;
            updater.MusicProperties.AlbumTitle = album ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(coverUrl) && Uri.TryCreate(coverUrl, UriKind.Absolute, out var uri))
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(uri);
            updater.Update();
        }
        catch { }
    }

    public void UpdatePlaybackState(bool isPlaying)
    {
        try { _smtc.PlaybackStatus = isPlaying ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused; }
        catch { }
    }

    public void UpdateTimeline(TimeSpan position, TimeSpan duration)
    {
        try
        {
            if (duration <= TimeSpan.Zero) return;
            _smtc.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                Position = position,
                MaxSeekTime = duration,
                EndTime = duration,
            });
        }
        catch { }
    }

    public void Dispose()
    {
        try
        {
            _smtc.ButtonPressed -= OnButtonPressed;
            _smtc.IsEnabled = false;
            _mediaPlayer.Dispose();
        }
        catch { }
    }
}
