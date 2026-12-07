using System;
using System.Text;

namespace ChumCatch.Net
{
    /// <summary>
    /// Little-endian reader over a received datagram. Reading past the end does not throw: it sets
    /// <see cref="Failed"/> and returns zeros, and the caller drops the packet — a short or hostile datagram never
    /// crashes the server.
    /// </summary>
    public sealed class PacketReader
    {
        byte[] _buffer;
        int _pos, _end;

        public bool Failed { get; private set; }
        public int Remaining => _end - _pos;

        public PacketReader Reset(byte[] buffer, int offset, int length)
        {
            _buffer = buffer;
            _pos = offset;
            _end = offset + length;
            Failed = false;
            return this;
        }

        bool Need(int n)
        {
            if (Failed || _pos + n > _end)
            {
                Failed = true;
                return false;
            }
            return true;
        }

        public byte U8() => Need(1) ? _buffer[_pos++] : (byte)0;
        public sbyte I8() => (sbyte)U8();

        public ushort U16()
        {
            if (!Need(2)) return 0;
            ushort v = (ushort)(_buffer[_pos] | _buffer[_pos + 1] << 8);
            _pos += 2;
            return v;
        }

        public short I16() => (short)U16();

        public uint U32()
        {
            if (!Need(4)) return 0;
            uint v = (uint)(_buffer[_pos] | _buffer[_pos + 1] << 8 | _buffer[_pos + 2] << 16 | _buffer[_pos + 3] << 24);
            _pos += 4;
            return v;
        }

        public int I32() => (int)U32();

        public float F32() => BitConverter.Int32BitsToSingle((int)U32());

        public double F64()
        {
            ulong lo = U32();
            ulong hi = U32();
            return BitConverter.Int64BitsToDouble((long)(lo | hi << 32));
        }

        public string Str()
        {
            int n = U8();
            if (!Need(n)) return "";
            var s = Encoding.UTF8.GetString(_buffer, _pos, n);
            _pos += n;
            return s;
        }
    }
}
