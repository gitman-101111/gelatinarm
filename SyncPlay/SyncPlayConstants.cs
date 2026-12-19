namespace Gelatinarm.SyncPlay
{
    public static class SyncPlayConstants
    {
        // The server's /socket endpoint; the session it joins is the one the REST calls belong
        // to, since both carry the same device id
        public const string SocketPath = "/socket";

        // Keep-alive interval when the server's ForceKeepAlive has not arrived yet: half of its
        // default 60 s timeout
        public const int DefaultKeepAliveSeconds = 30;

        public const int SocketReconnectInitialDelayMs = 1000;
        public const int SocketReconnectMaxDelayMs = 30000;

        // Time sync, as jellyfin-web does it: a quick burst to get a first estimate, then a slow
        // poll; the measurement with the lowest round trip of the last few is the one trusted
        public const int TimeSyncGreedyPings = 3;
        public const int TimeSyncGreedyIntervalMs = 1000;
        public const int TimeSyncIntervalMs = 60000;
        public const int TimeSyncMeasurementsKept = 8;

        // A Buffering report is sent only when buffering lasts this long: short stalls would
        // otherwise pause the whole group
        public const int BufferingReportDelayMs = 1000;

        // How long the player has to load and land on the group's position before it reports
        // Ready anyway (the server answers a wrong position with another seek)
        public const int PrepareTimeoutMs = 30000;

        // A seek that has not reported completion by then is taken as done; a seek to where the
        // player already is may never report
        public const int SeekCompletionTimeoutMs = 5000;

        // The server's MaxPlaybackOffset: a paused Ready further than this from the group's
        // position is answered with another Seek (WaitingGroupState), so the player seeks again
        // before reporting
        public const int PositionToleranceMs = 500;

        // Pause commands land on the group's position when the player is further off than this
        public const int PauseAlignToleranceMs = 300;

        // Drift correction while playing: the player seeks to the group's position once it is
        // this far off. Smaller drift is left alone; a seek costs a moment of buffering.
        public const int DriftCheckIntervalMs = 1000;
        public const int MinSkipToSyncDriftMs = 1000;

        // After the player starts or corrects itself, how long before drift is measured again
        public const int SyncSettleDelayMs = 2000;

        // An HLS seek further than this restarts the transcode at the target instead of seeking
        // within the current manifest
        public const int HlsRestartSeekThresholdSeconds = 60;
    }
}
