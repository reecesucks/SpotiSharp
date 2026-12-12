using Android.Content;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.Session;
using SpotiSharp.Models;
using SpotiSharpBackend;
using AndroidOS = Android.OS;

namespace SpotiSharp.Platforms.Android;

/// <summary>
/// Media3/ExoPlayer wrapper for streaming AudioBookshelf episodes. Entirely separate from
/// <see cref="SpotifyAppRemoteConnector"/> — no shared state, no shared queue, nothing Spotify.
/// Wires itself into <see cref="AudiobookshelfPlaybackCommands"/> the same way the Spotify connector
/// wires itself into <see cref="PlaybackCommands"/>. The player itself is a static singleton shared
/// with <see cref="AudiobookshelfPlaybackService"/>, which wraps it in a MediaSession for lock-screen
/// controls and background playback — see that class for why the player isn't owned by the service.
/// </summary>
internal static class AudiobookshelfPlayer
{
    private static IExoPlayer? _player;
    private static MediaSession? _session;
    private static bool _serviceStarted;
    private static PlaybackException? _lastLoggedError;
    private static readonly System.Threading.Timer _errorPollTimer = new(_ => PollForError(), null, 2000, 2000);

    /// <summary>Title/show/artwork of whatever was last loaded, kept here (rather than inside the
    /// service) because the service can be created/destroyed by the OS independently of playback -
    /// <see cref="AudiobookshelfPlaybackService"/> reads this when (re)building its notification.</summary>
    internal static AudiobookshelfNowPlayingInfo? CurrentInfo { get; private set; }

    internal static void Initialize()
    {
        AudiobookshelfPlaybackCommands.Load = Load;
        AudiobookshelfPlaybackCommands.Play = Play;
        AudiobookshelfPlaybackCommands.Pause = Pause;
        AudiobookshelfPlaybackCommands.SeekTo = SeekTo;
        AudiobookshelfPlaybackCommands.EnsureServiceActive = EnsureServiceStarted;
        // ExoPlayer enforces main-thread-only access to these properties and throws
        // Java.Lang.IllegalStateException otherwise - PlayerBarViewModel's shared polling loop
        // (UiLoop) that calls these getters runs on a background thread, so each one has to hop to
        // the main thread and block that background thread for the (fast) round trip, rather than
        // touching _player directly.
        AudiobookshelfPlaybackCommands.GetPositionMs = () => InvokeOnMainThread(() => (int)(_player?.CurrentPosition ?? 0));
        AudiobookshelfPlaybackCommands.GetDurationMs = () => InvokeOnMainThread(() => (int)Math.Max(_player?.Duration ?? 0, 0));
        AudiobookshelfPlaybackCommands.GetIsPlaying = () => InvokeOnMainThread(() => _player?.IsPlaying ?? false);
        AudiobookshelfPlaybackCommands.GetPlayWhenReady = () => InvokeOnMainThread(() => _player?.PlayWhenReady ?? false);
        AudiobookshelfPlaybackCommands.GetIsSuppressed = () => InvokeOnMainThread(() => (_player?.PlaybackSuppressionReason ?? 0) != 0);

        // Deliberately NOT starting the foreground service here: Android 12+ refuses a foreground
        // service start with no active, user-initiated media session behind it, and starting it this
        // early - before anything is playing - left it with nothing to show in a notification, so it
        // never called startForeground() in time and got killed by the OS. The service is started from
        // Load() instead, once playback is actually about to begin. What IS created eagerly here is the
        // MediaSession itself (see EnsureSession), so it already exists by the time the service's
        // OnGetSession asks for it - avoiding the earlier lock-screen-controls race.
        EnsureSession();
    }

    /// <summary>Lazily creates the single shared player. Internal so <see cref="AudiobookshelfPlaybackService"/>
    /// can wrap the same instance in a MediaSession rather than each owning a separate player.</summary>
    internal static IExoPlayer EnsurePlayer()
    {
        if (_player != null) return _player;

        var context = global::Android.App.Application.Context;
        // Without this, the CPU can sleep mid-decode once the screen locks - episodes stream over
        // HTTP, so playback stalls until something (e.g. opening the app) wakes it back up.
        // Audio focus and "becoming noisy" make this player follow Android's normal media rules:
        // - headphones/Bluetooth disconnecting pauses it instead of carrying on out of the speaker;
        // - another app (Spotify, a call, navigation) starting audio pauses it, so a podcast and
        //   Spotify never play at once. A brief interruption (a call, a nav prompt) pauses and then
        //   resumes by itself; speech content pauses rather than ducking, so no words are missed.
        // Starting this player takes focus in turn, which pauses Spotify the same way.
        var audioAttributes = new AudioAttributes.Builder()
            .SetUsage(C.UsageMedia)
            .SetContentType(C.AudioContentTypeSpeech)
            .Build();
        _player = new ExoPlayerBuilder(context)
            .SetWakeMode(C.WakeModeNetwork)
            .SetAudioAttributes(audioAttributes, true)
            .SetHandleAudioBecomingNoisy(true)
            .Build();
        return _player;
    }

    /// <summary>Lazily creates the single shared MediaSession wrapping <see cref="EnsurePlayer"/>'s player.
    /// Created here rather than in the service's OnCreate so it exists before playback starts.</summary>
    internal static MediaSession EnsureSession()
    {
        if (_session != null) return _session;

        var context = global::Android.App.Application.Context;
        // The session gets a logging wrapper rather than the player itself, so anything driven through
        // the session (a headset or car button, the lock screen, another controller app) leaves a line
        // in the log. SpotiSharp's own Play/Pause below talk to the player directly and aren't counted.
        _session = new MediaSession.Builder(context, new ControllerLoggingPlayer(EnsurePlayer())).Build();
        return _session;
    }

    /// <summary>Logs play/pause arriving through the podcast player's MediaSession - that is, from
    /// outside SpotiSharp: media buttons on headphones or a car adapter, the lock screen, and so on.</summary>
    private sealed class ControllerLoggingPlayer : ForwardingPlayer
    {
        public ControllerLoggingPlayer(IPlayer player) : base(player) { }

        public override void Play()
        {
            DiagnosticLog.Write($"[Buttons] podcast session told to play (was {DescribeState()})");
            base.Play();
        }

        public override void Pause()
        {
            DiagnosticLog.Write($"[Buttons] podcast session told to pause (was {DescribeState()})");
            base.Pause();
        }

        public override bool PlayWhenReady
        {
            get => base.PlayWhenReady;
            set
            {
                DiagnosticLog.Write($"[Buttons] podcast session told to {(value ? "play" : "pause")} via playWhenReady (was {DescribeState()})");
                base.PlayWhenReady = value;
            }
        }

        private string DescribeState() => PlayWhenReady ? "playing" : "paused";
    }

    private static void EnsureServiceStarted()
    {
        if (_serviceStarted) return;

        var context = global::Android.App.Application.Context;
        var intent = new Intent(context, typeof(AudiobookshelfPlaybackService));
        if (AndroidOS.Build.VERSION.SdkInt >= AndroidOS.BuildVersionCodes.O)
            context.StartForegroundService(intent);
        else
            context.StartService(intent);

        // Only reached if the call above didn't throw - Android can refuse a foreground-service
        // start fired from the background (Load()'s caller sees this as "load failed:
        // startForegroundService() not allowed"), and that refusal must leave this false. Setting
        // it unconditionally made a single refusal permanent: every later Load() (every stall
        // retry, every segment change) saw _serviceStarted already true and never tried again -
        // so the service, and with it AudioBookshelf's Doze/background-network exemption, stayed
        // off for the rest of the process's life even once the app was foregrounded again.
        _serviceStarted = true;
    }

    private static void Load(string streamUrl, IReadOnlyDictionary<string, string> headers, AudiobookshelfNowPlayingInfo info, int startPositionMs)
    {
        void LoadNow()
        {
            try
            {
                // Spotify and this player are two entirely separate audio tracks on the same device -
                // without this, starting an AB episode while a Spotify track is still playing leaves
                // both audible at once instead of Spotify yielding the way it would for any other app.
                PlaybackCommands.Pause?.Invoke();

                CurrentInfo = info;
                _lastLoggedError = null;
                var player = EnsurePlayer();
                EnsureServiceStarted();

                var isLocalFile = !streamUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                                   !streamUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

                var headerMap = new Dictionary<string, string>(headers);
                var httpDataSourceFactory = new DefaultHttpDataSource.Factory()
                    .SetDefaultRequestProperties(headerMap);
                // Wraps the HTTP factory so a downloaded episode's local file:// path is served by
                // FileDataSource instead, without a separate code path for the two sources.
                var dataSourceFactory = new DefaultDataSourceFactory(global::Android.App.Application.Context, httpDataSourceFactory);

                var mediaUri = isLocalFile
                    ? global::Android.Net.Uri.FromFile(new Java.IO.File(streamUrl))
                    : global::Android.Net.Uri.Parse(streamUrl);

                var metadata = new MediaMetadata.Builder()
                    .SetTitle(info.Title)
                    .SetArtist(info.ShowName)
                    .SetArtworkUri(global::Android.Net.Uri.Parse(info.ArtworkUrl))
                    .Build();

                var mediaItem = new MediaItem.Builder()
                    .SetUri(mediaUri)
                    .SetMediaMetadata(metadata)
                    .Build();

                player.SetMediaSource(new AndroidX.Media3.ExoPlayer.Source.ProgressiveMediaSource.Factory(dataSourceFactory)
                    .CreateMediaSource(mediaItem));
                player.Prepare();
                if (startPositionMs > 0) player.SeekTo(startPositionMs);
                player.Play();
                AudiobookshelfPlaybackService.UpdateNotification();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write($"[Audiobookshelf] load failed: {ex.Message}");
            }
        }

        if (MainThread.IsMainThread) LoadNow();
        else MainThread.BeginInvokeOnMainThread(LoadNow);
    }

    private static void Play()
    {
        // Normally already running by now (started on Radio's first tap this session), so this is
        // a no-op - but it's a cheap defensive retry in case the service was ever killed out from
        // under a live session, rather than resuming a player that's quietly lost its exemption.
        DiagnosticLog.Write("[Audiobookshelf] play requested by SpotiSharp");
        EnsureServiceStarted();
        PlaybackCommands.Pause?.Invoke();
        if (MainThread.IsMainThread) _player?.Play();
        else MainThread.BeginInvokeOnMainThread(() => _player?.Play());
        AudiobookshelfPlaybackService.UpdateNotification();
    }

    private static void Pause()
    {
        DiagnosticLog.Write("[Audiobookshelf] pause requested by SpotiSharp");
        if (MainThread.IsMainThread) _player?.Pause();
        else MainThread.BeginInvokeOnMainThread(() => _player?.Pause());
        AudiobookshelfPlaybackService.UpdateNotification();
    }

    private static void SeekTo(int positionMs)
    {
        if (MainThread.IsMainThread) _player?.SeekTo(positionMs);
        else MainThread.BeginInvokeOnMainThread(() => _player?.SeekTo(positionMs));
    }

    private static T InvokeOnMainThread<T>(Func<T> func)
    {
        if (MainThread.IsMainThread) return func();
        return MainThread.InvokeOnMainThreadAsync(func).GetAwaiter().GetResult();
    }

    /// <summary>Polled on a plain timer rather than via <c>Player.AddListener</c> - the Java interface's
    /// default methods aren't bound as default in this binding, so implementing only <c>OnPlayerError</c>
    /// threw <c>AbstractMethodError</c> on every other callback (e.g. OnAudioSessionIdChanged) and crashed
    /// the app on first playback. Without this, a stream/network failure (a 404, a dropped connection, an
    /// expired token) never reaches the diagnostic log - the episode just sits paused at position 0
    /// forever with nothing to say why.</summary>
    private static void PollForError()
    {
        var (error, playWhenReady, suppression) = InvokeOnMainThread(() =>
            (_player?.PlayerError, _player?.PlayWhenReady ?? false, _player?.PlaybackSuppressionReason ?? 0));

        LogStateChange(playWhenReady, suppression);

        if (error == null || ReferenceEquals(error, _lastLoggedError)) return;

        _lastLoggedError = error;
        DiagnosticLog.Write($"[Audiobookshelf] ExoPlayer error for \"{CurrentInfo?.Title}\": {error.ErrorCodeName} - {error.Message}");
    }

    private static bool? _loggedPlayWhenReady;
    private static int _loggedSuppression;

    /// <summary>Logs every play/pause flip and every audio-focus hold of the podcast player, whatever
    /// caused it (a button, a Bluetooth disconnect, another app taking audio, SpotiSharp itself), so the
    /// lines either side say which. Polled every 2s, so a quick pause-and-resume can slip between.</summary>
    private static void LogStateChange(bool playWhenReady, int suppression)
    {
        if (_player == null) return;

        if (_loggedPlayWhenReady != playWhenReady)
        {
            if (_loggedPlayWhenReady != null)
                DiagnosticLog.Write($"[Audiobookshelf] player is now {(playWhenReady ? "playing" : "paused")} (\"{CurrentInfo?.Title}\")");
            _loggedPlayWhenReady = playWhenReady;
        }

        if (_loggedSuppression != suppression)
        {
            DiagnosticLog.Write(suppression == 0
                ? "[Audiobookshelf] player no longer held back"
                : $"[Audiobookshelf] player held back by Android (suppression reason {suppression}: 1 = another app or a call has the audio)");
            _loggedSuppression = suppression;
        }
    }
}
