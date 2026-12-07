namespace ChumCatch.Net
{
    /// <summary>
    /// The open header of every datagram: type, the sender's packet number and the payload length — 5 bytes,
    /// little-endian. It stays readable (and, once encryption is on, authenticated) so the receiver can sort packets
    /// before touching the payload.
    /// </summary>
    public struct PacketHeader
    {
        public PacketType Type;
        public ushort Seq;
        public ushort PayloadSize;

        public PacketHeader(PacketType type, ushort seq, ushort payloadSize)
        {
            Type = type;
            Seq = seq;
            PayloadSize = payloadSize;
        }

        public void Write(byte[] buffer, int offset)
        {
            buffer[offset] = (byte)Type;
            buffer[offset + 1] = (byte)Seq;
            buffer[offset + 2] = (byte)(Seq >> 8);
            buffer[offset + 3] = (byte)PayloadSize;
            buffer[offset + 4] = (byte)(PayloadSize >> 8);
        }

        public static bool TryRead(byte[] buffer, int length, out PacketHeader header)
        {
            header = default;
            if (length < NetProtocol.HeaderSize) return false;
            header.Type = (PacketType)buffer[0];
            header.Seq = (ushort)(buffer[1] | buffer[2] << 8);
            header.PayloadSize = (ushort)(buffer[3] | buffer[4] << 8);
            return header.PayloadSize == length - NetProtocol.HeaderSize;
        }
    }
}
