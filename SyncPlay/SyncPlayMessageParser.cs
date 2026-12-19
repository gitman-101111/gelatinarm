using System;
using System.Globalization;
using System.Text.Json;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     Reads the SyncPlay WebSocket payloads, which the SDK does not model. Read by hand from
    ///     the document: lenient about missing fields, and no reflection for .NET Native.
    /// </summary>
    public static class SyncPlayMessageParser
    {
        public static SyncPlayCommand ParseCommand(JsonElement data)
        {
            if (data.ValueKind != JsonValueKind.Object ||
                !TryGetCommandType(data, "Command", out var commandType))
            {
                return null;
            }

            return new SyncPlayCommand
            {
                GroupId = GetGuid(data, "GroupId"),
                PlaylistItemId = GetGuid(data, "PlaylistItemId"),
                Command = commandType,
                When = GetUtcDateTime(data, "When") ?? DateTime.UtcNow,
                PositionTicks = GetInt64(data, "PositionTicks")
            };
        }

        public static SyncPlayGroupUpdate ParseGroupUpdate(JsonElement data)
        {
            if (data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return new SyncPlayGroupUpdate
            {
                GroupId = GetGuid(data, "GroupId"),
                Type = GetString(data, "Type"),
                Data = data.TryGetProperty("Data", out var payload) ? payload : default
            };
        }

        public static SyncPlayPlayQueue ParsePlayQueue(JsonElement data)
        {
            if (data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var queue = new SyncPlayPlayQueue
            {
                Reason = GetString(data, "Reason"),
                LastUpdate = GetUtcDateTime(data, "LastUpdate") ?? DateTime.UtcNow,
                PlayingItemIndex = (int)GetInt64(data, "PlayingItemIndex", -1),
                StartPositionTicks = GetInt64(data, "StartPositionTicks"),
                IsPlaying = data.TryGetProperty("IsPlaying", out var playing) && playing.ValueKind == JsonValueKind.True
            };

            if (data.TryGetProperty("Playlist", out var playlist) && playlist.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in playlist.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    queue.Items.Add(new SyncPlayQueueItem
                    {
                        ItemId = GetGuid(entry, "ItemId"),
                        PlaylistItemId = GetGuid(entry, "PlaylistItemId")
                    });
                }
            }

            return queue;
        }

        /// <summary>
        ///     A StateUpdate's new state and what caused it (the request type, such as Buffer or
        ///     Seek)
        /// </summary>
        public static bool TryParseStateUpdate(JsonElement data, out SyncPlayGroupState state, out string reason)
        {
            reason = null;
            state = SyncPlayGroupState.Idle;
            if (data.ValueKind != JsonValueKind.Object || !TryGetGroupState(data, "State", out state))
            {
                return false;
            }

            reason = GetString(data, "Reason");
            return true;
        }

        /// <summary>
        ///     A GroupJoined update's group: its name, state and members
        /// </summary>
        public static void ParseGroupInfo(JsonElement data, out string name, out SyncPlayGroupState state,
            out string[] participants)
        {
            name = GetString(data, "GroupName");
            state = TryGetGroupState(data, "State", out var parsed) ? parsed : SyncPlayGroupState.Idle;
            participants = Array.Empty<string>();

            if (data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("Participants", out var members) && members.ValueKind == JsonValueKind.Array)
            {
                var list = new string[members.GetArrayLength()];
                var i = 0;
                foreach (var member in members.EnumerateArray())
                {
                    list[i++] = member.ValueKind == JsonValueKind.String ? member.GetString() : string.Empty;
                }

                participants = list;
            }
        }

        public static string AsString(JsonElement data)
        {
            return data.ValueKind == JsonValueKind.String ? data.GetString() : null;
        }

        private static string GetString(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object &&
                   element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        // The server writes ids without dashes ("N"); Guid.TryParse reads either form
        private static Guid GetGuid(JsonElement element, string name)
        {
            var text = GetString(element, name);
            return text != null && Guid.TryParse(text, out var guid) ? guid : Guid.Empty;
        }

        private static long GetInt64(JsonElement element, string name, long fallback = 0)
        {
            return element.ValueKind == JsonValueKind.Object &&
                   element.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
                ? number
                : fallback;
        }

        private static DateTime? GetUtcDateTime(JsonElement element, string name)
        {
            var text = GetString(element, name);
            if (text == null)
            {
                return null;
            }

            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed.UtcDateTime
                : null;
        }

        // The server writes its enums by name. Matched by hand: no reflection for .NET Native.
        private static bool TryGetCommandType(JsonElement element, string name, out SyncPlayCommandType value)
        {
            switch (GetString(element, name))
            {
                case "Unpause":
                    value = SyncPlayCommandType.Unpause;
                    return true;
                case "Pause":
                    value = SyncPlayCommandType.Pause;
                    return true;
                case "Stop":
                    value = SyncPlayCommandType.Stop;
                    return true;
                case "Seek":
                    value = SyncPlayCommandType.Seek;
                    return true;
                default:
                    value = default;
                    return false;
            }
        }

        private static bool TryGetGroupState(JsonElement element, string name, out SyncPlayGroupState value)
        {
            switch (GetString(element, name))
            {
                case "Idle":
                    value = SyncPlayGroupState.Idle;
                    return true;
                case "Waiting":
                    value = SyncPlayGroupState.Waiting;
                    return true;
                case "Paused":
                    value = SyncPlayGroupState.Paused;
                    return true;
                case "Playing":
                    value = SyncPlayGroupState.Playing;
                    return true;
                default:
                    value = default;
                    return false;
            }
        }
    }
}
