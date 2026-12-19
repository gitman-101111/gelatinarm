using System;
using System.Collections.Generic;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     The group's play queue as the server last sent it (PlayQueueUpdate)
    /// </summary>
    public sealed class SyncPlayPlayQueue
    {
        // The server's PlayQueueUpdateReason: NewPlaylist, SetCurrentItem, NextItem, Queue...
        public string Reason { get; set; }
        public DateTime LastUpdate { get; set; }
        public List<SyncPlayQueueItem> Items { get; set; } = new List<SyncPlayQueueItem>();
        public int PlayingItemIndex { get; set; } = -1;
        public long StartPositionTicks { get; set; }
        public bool IsPlaying { get; set; }

        public SyncPlayQueueItem PlayingItem =>
            PlayingItemIndex >= 0 && PlayingItemIndex < Items.Count ? Items[PlayingItemIndex] : null;

        public bool HasNextItem => PlayingItemIndex >= 0 && PlayingItemIndex < Items.Count - 1;
    }
}
