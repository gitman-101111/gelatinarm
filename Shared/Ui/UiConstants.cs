namespace Gelatinarm.Shared.Ui
{
    public static class UiConstants
    {
        public const int MaxBackStackDepth = 10; // Prevent excessive memory usage

        // Media player controls auto-hide delay, in seconds (the Settings slider's range)
        public const int MinControlsHideDelaySeconds = 1;
        public const int MaxControlsHideDelaySeconds = 10;

        public const string TimeFormatHours = @"h\:mm\:ss";
        public const string TimeFormatMinutes = @"m\:ss";
        public const string TimeFormatHoursDisplay = "{0}h {1}m";
        public const string TimeFormatHoursOnly = "{0}h";
        public const string TimeFormatMinutesOnly = "{0}m";

        // How long a toast stays in the console's notification centre: it reports something
        // happening now, and selecting a stale one would only open the app. Long enough to be
        // read on screen, short enough that an app killed without warning leaves none behind.
        public const int ToastExpirySeconds = 15;
    }
}
