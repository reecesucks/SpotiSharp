using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.Media.Session;
using SpotiSharp.Models;
using SpotiSharp.ViewModels;
using SpotiSharpBackend;
using SpotiSharpBackend.Radio;
using AndroidOS = Android.OS;

namespace SpotiSharp.Platforms.Android;

/// <summary>The one media widget (notification, lock screen, media controls card) for a whole radio
/// session, whether the radio is on a Spotify song or an AudioBookshelf podcast segment.
///
/// It owns a plain Android <see cref="MediaSession"/> whose metadata and state are set by hand from
/// whatever the radio is playing, rather than a Media3 session around a player: during a song the
/// audio comes from the Spotify app, so there's no player of ours to wrap. Play/pause and next go
/// through <see cref="PlayerBarViewModel"/>, which already knows which engine is playing and makes
/// "next" advance the radio rather than Spotify's own queue.
///
/// The notification is shared by every foreground service involved (both radio services and the
/// AudioBookshelf playback service) under <see cref="NotificationId"/>, so only one ever shows.
/// Spotify's own widget still appears beside it during songs: no app can hide another app's.</summary>
internal static class RadioMediaWidget
{
    // The id both radio foreground services already used, so the widget simply takes their place.
    internal const int NotificationId = 7301;
    private const string ChannelId = "spotisharp_radio";

    internal const string ActionPlayPause = "com.companyname.spotisharp.radio.PLAY_PAUSE";
    internal const string ActionNext = "com.companyname.spotisharp.radio.NEXT";

    private static readonly object _lock = new();
    private static MediaSession? _session;
    private static System.Threading.Timer? _timer;
    private static bool _radioServiceRunning;

    // What was last pushed to the session/notification, so a tick only reposts on a real change.
    private static string? _shownKey;
    private static bool _shownPlaying;
    private static long _shownPositionMs;
    private static long _shownAtElapsedMs;

    // Spotify's snapshot carries no timestamp, so note when each new one was first seen.
    private static readonly object _snapshotLock = new();
    private static PlaybackSnapshot? _lastSpotifySnapshot;
    private static long _lastSpotifySnapshotAtElapsedMs;

    private static string? _artUrl;
    private static Bitmap? _art;
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    internal static bool IsRadioActive => RadioAudiobookshelfConductor.Instance.IsActive || RadioConductor.Instance.IsActive;

    /// <summary>Called by a radio foreground service as it starts: activates the session and starts
    /// following the radio. Safe to call more than once.</summary>
    internal static void Start()
    {
        lock (_lock)
        {
            _radioServiceRunning = true;
            EnsureSession().Active = true;
            EnsureTimer();
        }

        // The podcast service may already be showing its own notification (an episode played from
        // the Podcasts page before the radio started) - switch it over so there's only one.
        AudiobookshelfPlaybackService.RefreshForeground();
    }

    /// <summary>Called by a radio foreground service as it stops.</summary>
    internal static void Stop()
    {
        lock (_lock)
        {
            _radioServiceRunning = false;
            _shownKey = null;
        }

        // If a podcast is still playing it needs its own notification back. Checked again shortly
        // after, in case the radio still read as active at the moment its service stopped.
        AudiobookshelfPlaybackService.RefreshForeground();
        Task.Delay(1500).ContinueWith(_ => AudiobookshelfPlaybackService.RefreshForeground());
    }

    // Must be called while holding _lock.
    private static void EnsureTimer() => _timer ??= new System.Threading.Timer(_ => Refresh(), null, 1000, 1000);

    // Nothing is showing the widget any more: stop following playback. Must be called while holding _lock.
    private static void Shutdown()
    {
        _timer?.Dispose();
        _timer = null;
        _shownKey = null;
        if (_session != null) _session.Active = false;
    }

    private static bool IsShown => _radioServiceRunning || AudiobookshelfPlaybackService.IsShowingRadioWidget;

    private static MediaSession EnsureSession()
    {
        if (_session != null) return _session;

        var context = global::Android.App.Application.Context;
        _session = new MediaSession(context, "SpotiSharpRadio");
        _session.SetCallback(new SessionCallback());
        return _session;
    }

    /// <summary>The widget's notification as it stands right now, for a service's StartForeground.</summary>
    internal static Notification BuildNotification()
    {
        // Read outside the lock: the podcast player's getters block on the main thread, and the main
        // thread may itself be waiting on this lock.
        var state = ReadState();
        lock (_lock)
        {
            EnsureSession().Active = true;
            EnsureTimer();
            ApplyToSession(state);
            return BuildNotification(state);
        }
    }

    /// <summary>Re-reads what's playing and reposts the widget if anything visible changed. Runs every
    /// second while the radio service is up; also called straight after a tap so the icon flips at once.</summary>
    internal static void Refresh(bool force = false)
    {
        try
        {
            if (!IsShown)
            {
                lock (_lock) { if (!IsShown) Shutdown(); }
                return;
            }

            // Outside the lock, for the same reason as BuildNotification above.
            var state = ReadState();
            lock (_lock)
            {
                if (!IsShown) return;
                if (!force && !HasChanged(state)) return;

                ApplyToSession(state);
                var context = global::Android.App.Application.Context;
                var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
                manager?.Notify(NotificationId, BuildNotification(state));
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write($"[Widget] refresh failed: {ex.Message}");
        }
    }

    private sealed record WidgetState(string Title, string Subtitle, string? ImageUrl, bool IsPlaying,
        long PositionMs, long PositionAtElapsedMs, long DurationMs, bool IsPodcast)
    {
        public string Key => $"{Title}\n{Subtitle}\n{ImageUrl}\n{DurationMs}";
    }

    private static WidgetState ReadState()
    {
        var bar = PlayerBarViewModel.Instance;
        long now = AndroidOS.SystemClock.ElapsedRealtime();

        string title = bar.SongName ?? "SpotiSharp radio";
        string subtitle = string.Empty;
        string? imageUrl = bar.SongImageURL;

        // While a radio is running, its own item has the better labels (artist, show and part) and art.
        if (RadioAudiobookshelfConductor.Instance.IsActive && RadioAudiobookshelfConductor.Instance.CurrentItem is { } abItem)
        {
            title = abItem.Title ?? title;
            subtitle = abItem.Subtitle ?? string.Empty;
            imageUrl = string.IsNullOrEmpty(abItem.ImageUrl) ? imageUrl : abItem.ImageUrl;
        }
        else if (RadioConductor.Instance.IsActive && RadioConductor.Instance.CurrentItem is { } spotifyItem)
        {
            title = spotifyItem.Title ?? title;
            subtitle = spotifyItem.Subtitle ?? string.Empty;
            imageUrl = string.IsNullOrEmpty(spotifyItem.ImageUrl) ? imageUrl : spotifyItem.ImageUrl;
        }

        if (bar.IsPodcastSource)
        {
            bool playing = AudiobookshelfPlaybackCommands.GetPlayWhenReady?.Invoke() ?? bar.IsPlaying;
            long position = AudiobookshelfPlaybackCommands.GetPositionMs?.Invoke() ?? bar.ProgressMs;
            long duration = AudiobookshelfPlaybackCommands.GetDurationMs?.Invoke() ?? bar.DurationMs;
            return new WidgetState(title, subtitle, imageUrl, playing, position, now, duration, IsPodcast: true);
        }

        var snapshot = PlaybackStateStore.Instance.Snapshot;
        long sampledAt;
        lock (_snapshotLock)
        {
            if (!ReferenceEquals(snapshot, _lastSpotifySnapshot))
            {
                _lastSpotifySnapshot = snapshot;
                _lastSpotifySnapshotAtElapsedMs = now;
            }
            sampledAt = _lastSpotifySnapshotAtElapsedMs;
        }
        return new WidgetState(title, subtitle, imageUrl, bar.IsPlaying, snapshot.ProgressMs, sampledAt,
            snapshot.DurationMs, IsPodcast: false);
    }

    private static bool HasChanged(WidgetState state)
    {
        if (state.Key != _shownKey || state.IsPlaying != _shownPlaying) return true;

        // The widget animates its own progress from the last position it was given, so only a jump
        // (a seek, a stall, a new sample disagreeing by more than a couple of seconds) needs a repost.
        long projected = _shownPlaying
            ? _shownPositionMs + (AndroidOS.SystemClock.ElapsedRealtime() - _shownAtElapsedMs)
            : _shownPositionMs;
        long actual = state.PositionMs + (state.IsPlaying ? AndroidOS.SystemClock.ElapsedRealtime() - state.PositionAtElapsedMs : 0);
        return Math.Abs(projected - actual) > 2000;
    }

    private static void ApplyToSession(WidgetState state)
    {
        var session = EnsureSession();

        var metadata = new MediaMetadata.Builder()
            .PutString(MediaMetadata.MetadataKeyTitle, state.Title)!
            .PutString(MediaMetadata.MetadataKeyArtist, state.Subtitle)!
            .PutLong(MediaMetadata.MetadataKeyDuration, Math.Max(state.DurationMs, 0))!;
        var art = ArtFor(state.ImageUrl);
        if (art != null) metadata.PutBitmap(MediaMetadata.MetadataKeyAlbumArt, art);
        session.SetMetadata(metadata.Build());

        long actions = PlaybackState.ActionPlay | PlaybackState.ActionPause | PlaybackState.ActionPlayPause |
                       PlaybackState.ActionSkipToNext | PlaybackState.ActionSeekTo;
        var playbackState = new PlaybackState.Builder()
            .SetActions(actions)!
            .SetState(state.IsPlaying ? PlaybackStateCode.Playing : PlaybackStateCode.Paused,
                state.PositionMs, state.IsPlaying ? 1f : 0f, state.PositionAtElapsedMs)!
            .Build();
        session.SetPlaybackState(playbackState);

        _shownKey = state.Key;
        _shownPlaying = state.IsPlaying;
        _shownPositionMs = state.PositionMs;
        _shownAtElapsedMs = state.PositionAtElapsedMs;
    }

    private static Notification BuildNotification(WidgetState state)
    {
        var context = global::Android.App.Application.Context;

        if (AndroidOS.Build.VERSION.SdkInt >= AndroidOS.BuildVersionCodes.O)
        {
            var channel = new NotificationChannel(ChannelId, "Radio", NotificationImportance.Low);
            var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
            manager?.CreateNotificationChannel(channel);
        }

#pragma warning disable CS0618 // Notification.Action.Builder(int, ...) is fine on every API level this app runs on
        var playPause = new Notification.Action.Builder(
            state.IsPlaying ? global::Android.Resource.Drawable.IcMediaPause : global::Android.Resource.Drawable.IcMediaPlay,
            state.IsPlaying ? "Pause" : "Play",
            ActionIntent(context, ActionPlayPause, 1)).Build();
        var next = new Notification.Action.Builder(
            global::Android.Resource.Drawable.IcMediaNext, "Next", ActionIntent(context, ActionNext, 2)).Build();
#pragma warning restore CS0618

        var builder = AndroidOS.Build.VERSION.SdkInt >= AndroidOS.BuildVersionCodes.O
            ? new Notification.Builder(context, ChannelId)
#pragma warning disable CS0618 // pre-channel builder for API < 26
            : new Notification.Builder(context);
#pragma warning restore CS0618

        builder
            .SetContentTitle(state.Title)
            .SetContentText(state.Subtitle)
            .SetSmallIcon(global::Android.Resource.Drawable.IcMediaPlay)
            .SetOngoing(true)
            .SetVisibility(NotificationVisibility.Public)
            .AddAction(playPause)
            .AddAction(next)
            .SetStyle(new Notification.MediaStyle()
                .SetMediaSession(EnsureSession().SessionToken)
                .SetShowActionsInCompactView(0, 1));

        var art = ArtFor(state.ImageUrl);
        if (art != null) builder.SetLargeIcon(art);

        var launch = context.PackageManager?.GetLaunchIntentForPackage(context.PackageName!);
        if (launch != null)
            builder.SetContentIntent(PendingIntent.GetActivity(context, 0, launch, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable));

        return builder.Build()!;
    }

    private static PendingIntent ActionIntent(Context context, string action, int requestCode)
    {
        var intent = new Intent(context, typeof(RadioMediaWidgetReceiver)).SetAction(action);
        return PendingIntent.GetBroadcast(context, requestCode, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }

    /// <summary>The cached artwork for <paramref name="url"/>, or null while it's still downloading (the
    /// widget refreshes itself once it arrives). Only the current item's art is kept.</summary>
    private static Bitmap? ArtFor(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (url == _artUrl) return _art;

        _artUrl = url;
        _art = null;
        _ = Task.Run(async () =>
        {
            try
            {
                var bytes = await _http.GetByteArrayAsync(url);
                var bitmap = await BitmapFactory.DecodeByteArrayAsync(bytes, 0, bytes.Length);
                lock (_lock)
                {
                    if (_artUrl != url) return;
                    _art = bitmap;
                }
                Refresh(force: true);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write($"[Widget] artwork download failed: {ex.Message}");
            }
        });
        return null;
    }

    internal static void TogglePlayPause() => Dispatch(() => PlayerBarViewModel.Instance.TogglePlaying.Execute(null));

    internal static void Next() => Dispatch(() => PlayerBarViewModel.Instance.SongSkip.Execute(null));

    private static void Dispatch(Action action)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            action();
            // The bar's own state flips straight away; give the engines a moment, then catch up.
            Task.Delay(400).ContinueWith(_ => Refresh(force: true));
        });
    }

    private sealed class SessionCallback : MediaSession.Callback
    {
        // Logged before Android turns the press into OnPlay/OnPause/OnSkipToNext below, so a bug
        // report shows the raw key code each device sends (earbuds vs the car's aux adapter).
        public override bool OnMediaButtonEvent(Intent mediaButtonIntent)
        {
#pragma warning disable CS0618 // the typed overload needs API 33
            var key = mediaButtonIntent?.GetParcelableExtra(Intent.ExtraKeyEvent) as global::Android.Views.KeyEvent;
#pragma warning restore CS0618
            DiagnosticLog.Write(key == null
                ? "[Buttons] radio widget got a media button intent with no key event"
                : $"[Buttons] radio widget got {key.KeyCode} {key.Action} (repeat {key.RepeatCount}, device \"{key.Device?.Name ?? key.DeviceId.ToString()}\")" +
                  $" while the bar shows {(PlayerBarViewModel.Instance.IsPlaying ? "playing" : "paused")}");
            return base.OnMediaButtonEvent(mediaButtonIntent!);
        }

        public override void OnPlay()
        {
            DiagnosticLog.Write($"[Buttons] radio widget: play (bar shows {(PlayerBarViewModel.Instance.IsPlaying ? "playing, ignoring" : "paused")})");
            if (!PlayerBarViewModel.Instance.IsPlaying) TogglePlayPause();
        }

        public override void OnPause()
        {
            DiagnosticLog.Write($"[Buttons] radio widget: pause (bar shows {(PlayerBarViewModel.Instance.IsPlaying ? "playing" : "paused, ignoring")})");
            if (PlayerBarViewModel.Instance.IsPlaying) TogglePlayPause();
        }

        public override void OnSkipToNext()
        {
            DiagnosticLog.Write("[Buttons] radio widget: next");
            Next();
        }

        public override void OnSeekTo(long pos)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                var bar = PlayerBarViewModel.Instance;
                // Same caps as dragging the player bar: a podcast can't be sought past its section end.
                if (bar.IsPodcastSource) bar.CommitSeekDrag((int)Math.Min(pos, bar.SeekMaxMs));
                else PlaybackCommands.SeekTo?.Invoke((int)pos);
                Task.Delay(400).ContinueWith(_ => Refresh(force: true));
            });
        }
    }
}

/// <summary>Receives the widget notification's play/pause and next buttons.</summary>
[BroadcastReceiver(Exported = false)]
internal class RadioMediaWidgetReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        DiagnosticLog.Write($"[Buttons] radio widget notification button: {intent?.Action?.Split('.').LastOrDefault()}");
        switch (intent?.Action)
        {
            case RadioMediaWidget.ActionPlayPause:
                RadioMediaWidget.TogglePlayPause();
                break;
            case RadioMediaWidget.ActionNext:
                RadioMediaWidget.Next();
                break;
        }
    }
}
