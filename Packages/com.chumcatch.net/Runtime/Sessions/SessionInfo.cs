using System;

namespace ChumCatch.Net.Sessions
{
    /// <summary>
    /// The session directory contract (practice 7): the mobile-friendly equivalent of a platform session
    /// subsystem. A dedicated server publishes one session; clients search the directory, pick a session and get a
    /// connect string, then join over the game's own encrypted UDP transport.
    /// </summary>
    public static class SessionContract
    {
        public const string ProjectTag = "ChumCatch";
        public const string BuildId = "pr7-1";
        public const string MapName = "World";
        public const string GameMode = "Explore";
        public const string Version = "chumcatch-net-2";
        public const string DirectoryPort = "8080";
        public const string TokenHeader = "X-Session-Token";
    }

    /// <summary>
    /// One published session. Public fields (not properties) are the wire format: Unity reads it with JsonUtility,
    /// the server writes it with System.Text.Json IncludeFields, so both sides use this exact class.
    /// </summary>
    [Serializable]
    public sealed class SessionInfo
    {
        public string Id;
        public string Name;
        public string ProjectTag;
        public string BuildId;
        public string MapName;
        public string GameMode;
        public int MaxPlayers;
        public int Players;
        public string Host;
        public int Port;
        /// <summary>The server's long-term public key in hex, pinned by the client after joining.</summary>
        public string ServerKey;
        public string Version;
        public long UpdatedAtMs;
        public long ExpiresAtMs;

        public bool IsFull() => MaxPlayers > 0 && Players >= MaxPlayers;

        public bool HasValidConnect()
        {
            if (string.IsNullOrWhiteSpace(Host) || Port < 1 || Port > 65535) return false;
            if (Host.Length > 253) return false;
            foreach (char c in Host)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
            }
            return true;
        }

        public string ConnectString() => HasValidConnect() ? $"{Host.Trim()}:{Port}" : null;

        public SessionInfo Clone()
        {
            return new SessionInfo
            {
                Id = Id,
                Name = Name,
                ProjectTag = ProjectTag,
                BuildId = BuildId,
                MapName = MapName,
                GameMode = GameMode,
                MaxPlayers = MaxPlayers,
                Players = Players,
                Host = Host,
                Port = Port,
                ServerKey = ServerKey,
                Version = Version,
                UpdatedAtMs = UpdatedAtMs,
                ExpiresAtMs = ExpiresAtMs,
            };
        }

        public override string ToString()
        {
            return $"{Name ?? Id} ({MapName}/{GameMode}) {Players}/{MaxPlayers} {ConnectString() ?? "no address"}";
        }
    }

    /// <summary>JSON wrapper for the search response.</summary>
    [Serializable]
    public sealed class SessionList
    {
        public SessionInfo[] Sessions;
    }

    public sealed class SessionFilter
    {
        public string ProjectTag = SessionContract.ProjectTag;
        public string BuildId = SessionContract.BuildId;
        public string MapName;
        public string GameMode;
        public bool IncludeFull = true;

        public string ToQueryString()
        {
            var sb = new System.Text.StringBuilder();
            void Add(string key, string value)
            {
                if (string.IsNullOrEmpty(value)) return;
                if (sb.Length > 0) sb.Append('&');
                sb.Append(key).Append('=').Append(Uri.EscapeDataString(value));
            }
            Add("projectTag", ProjectTag);
            Add("buildId", BuildId);
            Add("mapName", MapName);
            Add("gameMode", GameMode);
            if (sb.Length > 0) sb.Append('&');
            sb.Append("includeFull=").Append(IncludeFull ? "1" : "0");
            return sb.ToString();
        }
    }
}
