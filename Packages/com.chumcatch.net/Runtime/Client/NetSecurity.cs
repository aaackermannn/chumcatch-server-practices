namespace ChumCatch.Net
{
    public enum SecureState : byte
    {
        /// <summary>Encryption is switched off: everything goes in the clear.</summary>
        Off,
        /// <summary>KEY_EXCHANGE sent, waiting for the server's.</summary>
        Handshaking,
        /// <summary>A session key is agreed; every packet both ways is sealed.</summary>
        Secure,
        /// <summary>The server's answer did not prove who it is (see <see cref="NetSecurity.Error"/>).</summary>
        Failed,
    }

    /// <summary>What the client knows about its encrypted session, for the network panel.</summary>
    public sealed class NetSecurity
    {
        public SecureState State;
        public HandshakeResult Error;
        /// <summary>The server's long-term key as a fingerprint (to compare with the server's log).</summary>
        public string ServerFingerprint;
        /// <summary>The server's key matched the one built into the client: this is the real server.</summary>
        public bool ServerVerified;
        /// <summary>A fingerprint of the session key, the same in the server's log for this client.</summary>
        public string KeyId;
        /// <summary>From the start of the connect to the agreed key, ms.</summary>
        public double HandshakeMs;
        public int KeyExchangesSent;
        /// <summary>Answers to the key exchange that did not prove to come from the server (forged or damaged).</summary>
        public int BadReplies;
        /// <summary>Plain packets thrown away because the session is meant to be encrypted.</summary>
        public long PlainDropped;
        internal SecureChannel Channel;

        public long Sealed => Channel?.Sealed ?? 0;
        public long Opened => Channel?.Opened ?? 0;
        public long AuthFailures => Channel?.AuthFailures ?? 0;
        public long Replays => Channel?.Replays ?? 0;
        public ulong SentCounter => Channel?.SentCounter ?? 0;

        internal void Reset(bool encryption)
        {
            State = encryption ? SecureState.Handshaking : SecureState.Off;
            Error = HandshakeResult.Ok;
            ServerFingerprint = null;
            ServerVerified = false;
            KeyId = null;
            HandshakeMs = 0;
            KeyExchangesSent = 0;
            BadReplies = 0;
            PlainDropped = 0;
            Channel = null;
        }
    }
}
