#if ANDROID
using Android.Content;
using Android.OS;

namespace SmartTerminal.Platforms.Android.Services;

/// <summary>
/// A PARTIAL wake lock (CPU stays on, screen may go off) held only while a shell job asked for it
/// via st-wake (wishlist P14, 2026-12-12: a pure-Python search ran at a tenth of its normal speed;
/// cause unknown, Doze or CPU throttling is a guess, so this is a likely fix, not a proven one).
/// Counted, so nested st-wake calls work. Released when the count reaches 0, when the last shell
/// ends (TabbedTerminalPage.UpdateKeepAlive), and in any case after MaxHold: a forgotten lock must
/// not drain the battery for days.
/// </summary>
public static class JobWakeLock
{
    private static readonly TimeSpan MaxHold = TimeSpan.FromHours(6);
    private static readonly object Gate = new();
    private static PowerManager.WakeLock? _lock;
    private static int _holders;

    public static void Acquire(Context context)
    {
        lock (Gate)
        {
            _holders++;
            if (_lock == null)
            {
                var pm = (PowerManager?)context.GetSystemService(Context.PowerService);
                _lock = pm?.NewWakeLock(WakeLockFlags.Partial, "SmartTerminal:st-wake");
            }
            // Re-arm the timeout on every acquire: the newest job gets the full MaxHold.
            _lock?.Acquire((long)MaxHold.TotalMilliseconds);
        }
    }

    public static void Release()
    {
        lock (Gate)
        {
            if (_holders > 0) _holders--;
            if (_holders == 0) ReleaseAllLocked();
        }
    }

    public static void ReleaseAll()
    {
        lock (Gate) { _holders = 0; ReleaseAllLocked(); }
    }

    private static void ReleaseAllLocked()
    {
        // Acquire() on a reference-counted lock stacks; release until Android says it is free.
        while (_lock != null && _lock.IsHeld)
        {
            try { _lock.Release(); } catch (Java.Lang.RuntimeException) { break; } // already timed out
        }
    }

    public static bool IsHeld { get { lock (Gate) return _lock?.IsHeld == true; } }
}
#endif
