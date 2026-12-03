using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;

namespace SmartTerminal;

[Activity(
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize
                         | ConfigChanges.Orientation
                         | ConfigChanges.UiMode
                         | ConfigChanges.ScreenLayout
                         | ConfigChanges.SmallestScreenSize
                         | ConfigChanges.Density
                         | ConfigChanges.Keyboard
                         | ConfigChanges.KeyboardHidden)]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // Fullscreen immersive — maximize terminal real estate
        if (Window != null)
        {
#pragma warning disable CA1422 // Deprecated on Android 35+, but still needed for older versions
            Window.SetStatusBarColor(Android.Graphics.Color.ParseColor("#1a1a2e"));
            Window.SetNavigationBarColor(Android.Graphics.Color.ParseColor("#1a1a2e"));
#pragma warning restore CA1422

            // Keep screen on while terminal is active
            Window.AddFlags(WindowManagerFlags.KeepScreenOn);

            // Adjust resize for soft keyboard
            Window.SetSoftInputMode(SoftInput.AdjustResize);

            // AdjustResize alone does NOT lift anything here. Measured on the S10 2026-12-03
            // (dumpsys window): sim={adjust=resize} but fitSides= empty, i.e. the window is laid
            // out edge-to-edge, and in that mode Android 11+ only REPORTS the keyboard's height
            // (IME insets) instead of shrinking the window. Result seen by the operator: the
            // keyboard covered the input line, the extra-keys bar and the tabs. So: pad the
            // content view's bottom by the part of the keyboard that sits above the navigation
            // bar (the bars are already handled; the tab bar sat right on them with no keyboard).
            var content = Window.DecorView.FindViewById(Android.Resource.Id.Content);
            if (content != null)
                AndroidX.Core.View.ViewCompat.SetOnApplyWindowInsetsListener(content, new KeyboardLift());
        }
    }

    sealed class KeyboardLift : Java.Lang.Object, AndroidX.Core.View.IOnApplyWindowInsetsListener
    {
        int _lastLift = -1;

        public AndroidX.Core.View.WindowInsetsCompat OnApplyWindowInsets(Android.Views.View? view, AndroidX.Core.View.WindowInsetsCompat? insets)
        {
            if (view == null || insets == null) return insets!;
            int keyboard = insets.GetInsets(AndroidX.Core.View.WindowInsetsCompat.Type.Ime()).Bottom;
            int bars = insets.GetInsets(AndroidX.Core.View.WindowInsetsCompat.Type.SystemBars()).Bottom;
            int lift = Math.Max(0, keyboard - bars);
            if (lift != _lastLift)
            {
                _lastLift = lift;
                view.SetPadding(view.PaddingLeft, view.PaddingTop, view.PaddingRight, lift);
                Android.Util.Log.Info("SmartTerminal.Keyboard", $"keyboard lift={lift}px (ime={keyboard} bars={bars})");
            }
            return insets;
        }
    }
}
