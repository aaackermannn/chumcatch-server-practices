using System;
using System.Text;

namespace ChumCatch.Net
{
    /// <summary>Little-endian writer into a reusable buffer; the header is written last, once the length is known.</summary>
    public sealed class PacketWriter
    {
        readonly byte[] _buffer = new byte[NetProtocol.MaxPlainPacket];
        int _pos;
        PacketType _type;

        public byte[] Buffer => _buffer;
        public int Length => _pos;

        public PacketWriter Begin(PacketType type)
        {
            _type = type;
            _pos = NetProtocol.HeaderSize;
            return this;
        }

        /// <summary>Writes the header with the payload length and returns the datagram's length.</summary>
        public int Finish(ushort seq)
        {
            new PacketHeader(_type, seq, (ushort)(_pos - NetProtocol.HeaderSize)).Write(_buffer, 0);
            return _pos;
        }

        public int Remaining => _buffer.Length - _pos;

        public void U8(byte v) => _buffer[_pos++] = v;
        public void I8(sbyte v) => _buffer[_pos++] = (byte)v;

        public void U16(ushort v)
        {
            _buffer[_pos++] = (byte)v;
            _buffer[_pos++] = (byte)(v >> 8);
        }

        public void I16(short v) => U16((ushort)v);

        public void U32(uint v)
        {
            _buffer[_pos++] = (byte)v;
            _buffer[_pos++] = (byte)(v >> 8);
            _buffer[_pos++] = (byte)(v >> 16);
            _buffer[_pos++] = (byte)(v >> 24);
        }

        public void I32(int v) => U32((uint)v);

        public void F32(float v) => U32((uint)BitConverter.SingleToInt32Bits(v));

        public void F64(double v)
        {
            ulong bits = (ulong)BitConverter.DoubleToInt64Bits(v);
            U32((uint)bits);
            U32((uint)(bits >> 32));
        }

        /// <summary>A short UTF-8 string with a one-byte length, cut to <paramref name="maxBytes"/>.</summary>
        public void Str(string s, int maxBytes = 32)
        {
            var bytes = Encoding.UTF8.GetBytes(s ?? "");
            int n = Math.Min(bytes.Length, Math.Min(maxBytes, 255));
            // Never cut a multi-byte character in half.
            while (n > 0 && n < bytes.Length && (bytes[n] & 0xC0) == 0x80) n--;
            U8((byte)n);
            Array.Copy(bytes, 0, _buffer, _pos, n);
            _pos += n;
        }

        public void Bytes(byte[] src, int offset, int count)
        {
            Array.Copy(src, offset, _buffer, _pos, count);
            _pos += count;
        }
    }
}
