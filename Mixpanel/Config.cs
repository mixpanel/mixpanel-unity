namespace mixpanel
{
    internal static class Config
    {
        // Can be overriden by MixpanelSettings
        internal static string TrackUrl = "https://api.mixpanel.com/track/?ip=1";
        internal static string EngageUrl = "https://api.mixpanel.com/engage/?ip=1";
        internal static bool ShowDebug = false;
        internal static bool ManualInitialization = false;
        internal static float FlushInterval = 60f;

        internal static int BatchSize = 50;

        // Max items kept in each queue (events, people updates); 0 means no limit. WebGL caps
        // PlayerPrefs at ~1 MB, shared with the game's own saves, so the queue is capped there by
        // default. Other platforms have no such quota and keep the previous unlimited queue.
#if UNITY_WEBGL
        internal const int DefaultMaxQueueSize = 500;
#else
        internal const int DefaultMaxQueueSize = 0;
#endif
        internal static int MaxQueueSize = DefaultMaxQueueSize;
    }
}