using System;
using System.Text.Json;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     A change to the group: who joined or left, its state, its queue, or a refusal. The
    ///     shape of <see cref="Data" /> depends on <see cref="Type" />.
    /// </summary>
    public sealed class SyncPlayGroupUpdate
    {
        public Guid GroupId { get; set; }

        // The server's GroupUpdateType: UserJoined, UserLeft, GroupJoined, GroupLeft,
        // StateUpdate, PlayQueue, NotInGroup, GroupDoesNotExist, CreateGroupDenied,
        // JoinGroupDenied, LibraryAccessDenied
        public string Type { get; set; }

        public JsonElement Data { get; set; }
    }
}
