using System.Text.Json;

namespace Gelatinarm.SyncPlay
{
    /// <summary>
    ///     One message from the server's WebSocket: its type and its payload, detached from the
    ///     document it was read from
    /// </summary>
    public sealed class ServerSocketMessage
    {
        public ServerSocketMessage(string messageType, JsonElement data)
        {
            MessageType = messageType;
            Data = data;
        }

        public string MessageType { get; }

        // Undefined when the message carries no Data
        public JsonElement Data { get; }
    }
}
