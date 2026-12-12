using Android.App;
using Android.Content;
using Android.OS;
using AndroidOS = Android.OS;

namespace SpotiSharp.Platforms.Android;

// A do-nothing foreground service whose only job is to keep the app process alive
// (and exempt from Doze) while the radio is playing, so the conductor's 2s poll
// keeps running with the screen off. The playback itself happens in Spotify.
// (ForegroundService)2 == FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK; using the int avoids
// enum-member naming differences across android api bindings. media playback has no
// daily runtime cap (unlike data sync), which suits long radio sessions
[Service(Exported = false, ForegroundServiceType = (global::Android.Content.PM.ForegroundService)2)]
public class RadioAudiobookshelfForegroundService : Service
{
    private NoisyAudioReceiver _noisyReceiver;

    public override IBinder OnBind(Intent intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();

        _noisyReceiver = new NoisyAudioReceiver();
        var filter = new IntentFilter(global::Android.Media.AudioManager.ActionAudioBecomingNoisy);
        if (AndroidOS.Build.VERSION.SdkInt >= AndroidOS.BuildVersionCodes.Tiramisu)
            RegisterReceiver(_noisyReceiver, filter, ReceiverFlags.NotExported);
        else
            RegisterReceiver(_noisyReceiver, filter);
    }

    public override void OnDestroy()
    {
        SpotiSharpBackend.DiagnosticLog.Write("[System] radio foreground service stopped");
        RadioMediaWidget.Stop();
        if (_noisyReceiver != null) UnregisterReceiver(_noisyReceiver);
        _noisyReceiver = null;
        base.OnDestroy();
    }

    private class NoisyAudioReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context context, Intent intent) =>
            SpotiSharpBackend.DiagnosticLog.Write("[System] audio output disconnected (headphones/Bluetooth), Spotify will pause");
    }

    public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
    {
        // a sticky service restarted by Android after it killed the process gets a null intent
        SpotiSharpBackend.DiagnosticLog.Write(intent == null
            ? "[System] radio foreground service restarted by Android (the process had been killed)"
            : "[System] radio foreground service started");
        // The notification is the radio's media widget (see RadioMediaWidget): what's playing, with
        // play/pause and next, for songs and podcast segments alike.
        StartForeground(RadioMediaWidget.NotificationId, RadioMediaWidget.BuildNotification());
        RadioMediaWidget.Start();
        return StartCommandResult.Sticky;
    }
}
