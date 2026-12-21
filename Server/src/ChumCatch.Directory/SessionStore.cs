using System;
using System.Collections.Generic;
using System.Linq;
using ChumCatch.Net.Sessions;

namespace ChumCatch.Directory
{
    /// <summary>
    /// The in-memory list of published sessions. A session lives while its server renews it: every write sets
    /// ExpiresAtMs = now + TTL, and an entry that was not renewed (the server crashed, the network broke) is dropped
    /// on the next access. Pure C# with an injected clock so the TTL is tested without waiting.
    /// </summary>
    public sealed class SessionStore
    {
        readonly object _lock = new object();
        readonly Dictionary<string, SessionInfo> _sessions = new Dictionary<string, SessionInfo>(StringComparer.Ordinal);
        readonly Func<long> _nowMs;

        public long TtlMs { get; }

        public SessionStore(Func<long> nowMs, long ttlMs)
        {
            _nowMs = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
            if (ttlMs <= 0) throw new ArgumentOutOfRangeException(nameof(ttlMs));
            TtlMs = ttlMs;
        }

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    SweepLocked(_nowMs());
                    return _sessions.Count;
                }
            }
        }

        /// <summary>Creates or replaces a session. Throws <see cref="ArgumentException"/> for an invalid record.</summary>
        public SessionInfo Upsert(SessionInfo input, out bool created)
        {
            if (!TryValidate(input, out string error)) throw new ArgumentException(error, nameof(input));
            lock (_lock)
            {
                long now = _nowMs();
                SweepLocked(now);
                bool exists = _sessions.TryGetValue(input.Id, out var existing);
                var stored = input.Clone();
                if (exists && stored.ServerKey == null) stored.ServerKey = existing.ServerKey;
                stored.UpdatedAtMs = now;
                stored.ExpiresAtMs = now + TtlMs;
                _sessions[stored.Id] = stored;
                created = !exists;
                return stored.Clone();
            }
        }

        /// <summary>
        /// Renews a known session (heartbeat or changed occupancy). Returns null when the session is gone, so the
        /// publisher knows to register it again after a directory restart or an expired entry.
        /// </summary>
        public SessionInfo Heartbeat(string id, SessionInfo input)
        {
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("session id expected", nameof(id));
            var update = input?.Clone() ?? new SessionInfo();
            if (string.IsNullOrEmpty(update.Id)) update.Id = id;
            if (!string.Equals(update.Id, id, StringComparison.Ordinal))
                throw new ArgumentException("body id does not match the path id", nameof(input));
            if (!TryValidate(update, out string error)) throw new ArgumentException(error, nameof(input));
            lock (_lock)
            {
                long now = _nowMs();
                SweepLocked(now);
                if (!_sessions.TryGetValue(id, out var existing)) return null;
                var stored = update.Clone();
                if (stored.ServerKey == null) stored.ServerKey = existing.ServerKey;
                stored.UpdatedAtMs = now;
                stored.ExpiresAtMs = now + TtlMs;
                _sessions[id] = stored;
                return stored.Clone();
            }
        }

        public bool Remove(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            lock (_lock)
            {
                SweepLocked(_nowMs());
                return _sessions.Remove(id);
            }
        }

        public SessionInfo Get(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            lock (_lock)
            {
                SweepLocked(_nowMs());
                return _sessions.TryGetValue(id, out var stored) ? stored.Clone() : null;
            }
        }

        /// <summary>Active sessions that pass the filters, in a stable order (name, then id).</summary>
        public SessionInfo[] Search(SessionFilter filter)
        {
            filter ??= new SessionFilter();
            lock (_lock)
            {
                SweepLocked(_nowMs());
                var result = new List<SessionInfo>();
                foreach (var s in _sessions.Values)
                {
                    if (!Matches(s, filter)) continue;
                    result.Add(s.Clone());
                }
                return result.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(s => s.Id, StringComparer.Ordinal)
                    .ToArray();
            }
        }

        /// <summary>Drops expired sessions and returns how many were removed.</summary>
        public int Sweep()
        {
            lock (_lock) return SweepLocked(_nowMs());
        }

        int SweepLocked(long now)
        {
            List<string> expired = null;
            foreach (var kv in _sessions)
            {
                if (kv.Value.ExpiresAtMs <= now) (expired ??= new List<string>()).Add(kv.Key);
            }
            if (expired == null) return 0;
            foreach (var id in expired) _sessions.Remove(id);
            return expired.Count;
        }

        static bool Matches(SessionInfo s, SessionFilter filter)
        {
            if (!MatchesText(s.ProjectTag, filter.ProjectTag)) return false;
            if (!MatchesText(s.BuildId, filter.BuildId)) return false;
            if (!MatchesText(s.MapName, filter.MapName)) return false;
            if (!MatchesText(s.GameMode, filter.GameMode)) return false;
            if (!filter.IncludeFull && s.IsFull()) return false;
            return true;
        }

        static bool MatchesText(string value, string wanted)
        {
            if (string.IsNullOrEmpty(wanted)) return true;
            return string.Equals(value ?? "", wanted, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Ids are used in the URL path, so only letters, digits and ._- are allowed.</summary>
        public static bool TryValidateId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
            foreach (char c in id)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.';
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>The record rules shared by registration and heartbeats. Empty text means invalid.</summary>
        public static bool TryValidate(SessionInfo s, out string error)
        {
            if (s == null) { error = "empty body"; return false; }
            if (!TryValidateId(s.Id)) { error = "id must be 1..64 letters, digits, '-', '_' or '.'"; return false; }
            if (!ValidText(s.Name, 64, out error, "name")) return false;
            if (!ValidText(s.ProjectTag, 32, out error, "projectTag")) return false;
            if (!ValidText(s.BuildId, 64, out error, "buildId")) return false;
            if (!ValidText(s.MapName, 64, out error, "mapName")) return false;
            if (!ValidText(s.GameMode, 64, out error, "gameMode")) return false;
            if (!ValidText(s.Version, 32, out error, "version")) return false;
            if (s.MaxPlayers < 1 || s.MaxPlayers > 256) { error = "maxPlayers must be 1..256"; return false; }
            if (s.Players < 0 || s.Players > s.MaxPlayers) { error = "players must be 0..maxPlayers"; return false; }
            if (!s.HasValidConnect()) { error = "host or port is not a valid connect address"; return false; }
            if (s.ServerKey != null)
            {
                if (s.ServerKey.Length != 64) { error = "serverKey must be 64 hex digits"; return false; }
                foreach (char c in s.ServerKey)
                {
                    bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                    if (!hex) { error = "serverKey must be lowercase hex"; return false; }
                }
            }
            error = null;
            return true;
        }

        static bool ValidText(string value, int max, out string error, string field)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > max)
            {
                error = $"{field} must be 1..{max} characters";
                return false;
            }
            foreach (char c in value)
            {
                if (char.IsControl(c))
                {
                    error = $"{field} contains a control character";
                    return false;
                }
            }
            error = null;
            return true;
        }
    }
}
