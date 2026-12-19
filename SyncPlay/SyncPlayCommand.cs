using System;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     What every member of the group does at <see cref="When" /> (server time): play, pause
    ///     or seek from <see cref="PositionTicks" />, or stop
    /// </summary>
    public sealed class SyncPlayCommand
    {
        public Guid GroupId { get; set; }
        public Guid PlaylistItemId { get; set; }
        public SyncPlayCommandType Command { get; set; }
        public DateTime When { get; set; }
        public long PositionTicks { get; set; }

        public bool IsSameAs(SyncPlayCommand other)
        {
            return other != null &&
                   other.Command == Command &&
                   other.PlaylistItemId == PlaylistItemId &&
                   other.When == When &&
                   other.PositionTicks == PositionTicks;
        }
    }
}
