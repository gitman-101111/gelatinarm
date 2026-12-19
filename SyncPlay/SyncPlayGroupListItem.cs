using System;
using Jellyfin.Sdk.Generated.Models;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     A group on the server, as the SyncPlay page lists it
    /// </summary>
    public sealed class SyncPlayGroupListItem
    {
        public SyncPlayGroupListItem(GroupInfoDto group)
        {
            GroupId = group.GroupId ?? Guid.Empty;
            Name = string.IsNullOrWhiteSpace(group.GroupName) ? "Unnamed group" : group.GroupName;

            var members = group.Participants?.Count ?? 0;
            var people = members == 1 ? "1 person" : $"{members} people";
            Details = group.State.HasValue ? $"{people} · {group.State.Value}" : people;
        }

        public Guid GroupId { get; }
        public string Name { get; }
        public string Details { get; }
    }
}
