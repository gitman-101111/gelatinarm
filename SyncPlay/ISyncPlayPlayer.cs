using System;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     What SyncPlay needs of the video player. Every member is called on the UI thread;
    ///     positions are in the item (an HLS stream's manifest offset included).
    /// </summary>
    public interface ISyncPlayPlayer
    {
        /// <summary>
        ///     The stream is open, has played, and its own resume handling is done: SyncPlay may
        ///     move it
        /// </summary>
        bool HasStarted { get; }

        bool IsBuffering { get; }
        bool IsPlaying { get; }
        TimeSpan Position { get; }
        TimeSpan Duration { get; }

        void Play();
        void Pause();

        /// <summary>
        ///     Moves to <paramref name="position" />. Returns true when that meant reopening the
        ///     stream (an HLS jump outside the current transcode), so the player has not started
        ///     again yet.
        /// </summary>
        bool SeekTo(TimeSpan position);

        /// <summary>
        ///     The group has stopped: leave the player
        /// </summary>
        void LeaveForGroupStop();
    }
}
