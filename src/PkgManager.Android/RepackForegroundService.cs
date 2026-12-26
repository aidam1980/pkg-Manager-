using Android.App;
using Android.Content;
using Android.OS;
using Android.Runtime;

[assembly: UsesPermission(Android.Manifest.Permission.ForegroundService)]
[assembly: UsesPermission(Android.Manifest.Permission.ForegroundServiceDataSync)]
[assembly: UsesPermission(Android.Manifest.Permission.PostNotifications)]
[assembly: UsesPermission(Android.Manifest.Permission.WakeLock)]
[assembly: UsesPermission(Android.Manifest.Permission.RequestIgnoreBatteryOptimizations)]

namespace PkgManager.Android;

[Service(Exported = false, ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeDataSync)]
public sealed class RepackForegroundService : Service
{
    private const string ChannelId = "repack_progress";
    private const int NotificationId = 42;
    private PowerManager.WakeLock? wakeLock;
    public static bool IsActive { get; private set; }

    public static void Start(Context context, string message)
    {
        var intent = new Intent(context, typeof(RepackForegroundService));
        intent.SetAction("start");
        intent.PutExtra("message", message);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            context.StartForegroundService(intent);
        else
            context.StartService(intent);
    }

    public static void Update(Context context, string message)
    {
        var intent = new Intent(context, typeof(RepackForegroundService));
        intent.SetAction("update");
        intent.PutExtra("message", message);
        try { context.StartService(intent); } catch (Java.Lang.IllegalStateException) { }
    }

    public static void Stop(Context context)
    {
        try { context.StopService(new Intent(context, typeof(RepackForegroundService))); } catch { }
    }

    public override void OnCreate()
    {
        base.OnCreate();
        IsActive = true;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
        {
            var channel = new NotificationChannel(ChannelId, "Package repack", NotificationImportance.Low)
            {
                Description = "Progress while rebuilding a package"
            };
            (GetSystemService(NotificationService) as NotificationManager)?.CreateNotificationChannel(channel);
        }
        var power = GetSystemService(PowerService) as PowerManager;
        wakeLock = power?.NewWakeLock(WakeLockFlags.Partial, "PkgManager:Repack");
        wakeLock?.Acquire();
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var message = intent?.GetStringExtra("message") ?? "Rebuilding package…";
        var notification = BuildNotification(message);
        if (intent?.Action == "start")
            StartForeground(NotificationId, notification);
        else
            (GetSystemService(NotificationService) as NotificationManager)?.Notify(NotificationId, notification);
        return StartCommandResult.NotSticky;
    }

    private Notification BuildNotification(string message)
    {
#pragma warning disable CS0618
        var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
#pragma warning restore CS0618
        return builder.SetContentTitle("Rebuilding PKG")
            .SetContentText(message)
            .SetSmallIcon(global::Android.Resource.Drawable.StatSysDownload)
            .SetContentIntent(PendingIntent.GetActivity(this, 0,
                new Intent(this, typeof(MainActivity)),
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable))
            .SetProgress(100, GetPercent(message), !message.Contains('%'))
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .Build();
    }

    private static int GetPercent(string message)
    {
        var marker = message.LastIndexOf(": ", StringComparison.Ordinal);
        return marker >= 0 && message.EndsWith('%') &&
               int.TryParse(message.AsSpan(marker + 2, message.Length - marker - 3), out var percent)
            ? Math.Clamp(percent, 0, 100)
            : 0;
    }

    public override void OnDestroy()
    {
        IsActive = false;
        if (wakeLock?.IsHeld == true) wakeLock.Release();
        wakeLock?.Dispose();
        base.OnDestroy();
    }

    public override IBinder? OnBind(Intent? intent) => null;
}
