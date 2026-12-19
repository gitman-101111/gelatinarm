using System;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     An entry in the group's play queue. The same item can be queued twice; the playlist
    ///     item id tells the entries apart.
    /// </summary>
    public sealed class SyncPlayQueueItem
    {
        public Guid ItemId { get; set; }
        public Guid PlaylistItemId { get; set; }
    }
}
