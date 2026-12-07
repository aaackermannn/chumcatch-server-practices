namespace ChumCatch.Net
{
    public enum NetEventKind
    {
        Connecting,
        Connected,
        Disconnected,
        /// <summary>No answer from the server for a while.</summary>
        Lost,
        Rejected,
        PlayerJoined,
        PlayerLeft,
        /// <summary>The client dashed at once, before the server knew (prediction on).</summary>
        DashPredicted,
        /// <summary>The client's own rules refused the dash (cooldown, stamina…): nothing was sent as a dash.</summary>
        DashRefusedLocally,
        DashAccepted,
        DashRejected,
        /// <summary>The server's state disagreed with the prediction: the client took it and replayed its inputs.</summary>
        Correction,
        Teleported,
        /// <summary>The key is agreed; from now on everything is encrypted (Value: ms from the start of the connect).</summary>
        Secured,
        /// <summary>The server could not prove its identity (Value: the <see cref="HandshakeResult"/>): not connected.</summary>
        Untrusted,
    }

    /// <summary>
    /// A line for the debug panel's log. Carries numbers, not text, so the game can word it in the player's language.
    /// </summary>
    public struct NetEvent
    {
        public NetEventKind Kind;
        public double AtMs;
        /// <summary>Milliseconds, metres or a count, depending on the kind.</summary>
        public float Value;
        public DashVerdict Verdict;
        public string Name;
        /// <summary>Inputs replayed after a correction.</summary>
        public int Count;

        public override string ToString() => Kind switch
        {
            NetEventKind.Correction => $"Correction {Value:0.00} m, replayed {Count}",
            NetEventKind.DashAccepted => $"Dash accepted by server after {Value:0} ms",
            NetEventKind.DashRejected => $"Dash rejected by server: {Verdict} (after {Value:0} ms)",
            NetEventKind.PlayerJoined => $"{Name} joined",
            NetEventKind.PlayerLeft => $"{Name} left",
            NetEventKind.Secured => $"Encrypted session after {Value:0} ms",
            NetEventKind.Untrusted => $"Server not trusted: {(HandshakeResult)(int)Value}",
            _ => Kind.ToString(),
        };
    }
}
