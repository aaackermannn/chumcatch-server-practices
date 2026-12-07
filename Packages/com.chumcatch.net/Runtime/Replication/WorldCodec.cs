namespace ChumCatch.Net
{
    /// <summary>One object in a WORLD packet: which fields follow, and their values.</summary>
    public struct EntityUpdate
    {
        public ushort Id;
        public EntityFields Fields;
        public EntityState State;
    }

    /// <summary>
    /// The WORLD packet: <c>u32 server time · u8 epoch · u8 format · u8 count</c>, then the updates —
    /// <c>u16 id · u8 fields</c> and only the fields named. The epoch changes when the server starts the client's
    /// view over (the client switched optimisations): the client drops what it has and late packets of the old epoch.
    /// </summary>
    public static class WorldCodec
    {
        public const int HeaderSize = 4 + 1 + 1 + 1;
        const byte FormatQuantized = 1;

        public static void WriteHeader(PacketWriter w, uint serverTimeMs, byte epoch, bool quantized)
        {
            w.U32(serverTimeMs);
            w.U8(epoch);
            w.U8(quantized ? FormatQuantized : (byte)0);
            w.U8(0); // count, patched by SetCount
        }

        /// <summary>The count byte sits right before the first update.</summary>
        public static void SetCount(PacketWriter w, int count) =>
            w.Buffer[NetProtocol.HeaderSize + HeaderSize - 1] = (byte)count;

        public static void ReadHeader(PacketReader r, out uint serverTimeMs, out byte epoch, out bool quantized, out int count)
        {
            serverTimeMs = r.U32();
            epoch = r.U8();
            quantized = (r.U8() & FormatQuantized) != 0;
            count = r.U8();
        }

        public static int Size(EntityFields f, bool quantized)
        {
            int n = 3;
            if ((f & EntityFields.Create) != 0) n += 2;
            if ((f & EntityFields.Position) != 0) n += quantized ? 4 : 8;
            if ((f & EntityFields.Heading) != 0) n += quantized ? 1 : 4;
            if ((f & EntityFields.Speed) != 0) n += quantized ? 1 : 4;
            if ((f & EntityFields.State) != 0) n += 1;
            if ((f & EntityFields.Extra) != 0) n += 1;
            return n;
        }

        public static void Write(PacketWriter w, in EntityUpdate u, bool quantized)
        {
            var f = u.Fields;
            var s = u.State;
            w.U16(u.Id);
            w.U8((byte)f);
            if ((f & EntityFields.Create) != 0)
            {
                w.U8((byte)s.Kind);
                w.U8(s.Species);
            }
            if ((f & EntityFields.Position) != 0)
            {
                if (quantized)
                {
                    w.I16(NetQuant.Pos(s.X));
                    w.I16(NetQuant.Pos(s.Z));
                }
                else
                {
                    w.F32(s.X);
                    w.F32(s.Z);
                }
            }
            if ((f & EntityFields.Heading) != 0)
            {
                if (quantized) w.U8(NetQuant.Heading(s.Heading));
                else w.F32(s.Heading);
            }
            if ((f & EntityFields.Speed) != 0)
            {
                if (quantized) w.U8(NetQuant.Speed(s.Speed));
                else w.F32(s.Speed);
            }
            if ((f & EntityFields.State) != 0) w.U8(s.State);
            if ((f & EntityFields.Extra) != 0) w.U8(s.Extra);
        }

        public static EntityUpdate Read(PacketReader r, bool quantized)
        {
            var u = new EntityUpdate { Id = r.U16(), Fields = (EntityFields)r.U8() };
            var f = u.Fields;
            if ((f & EntityFields.Create) != 0)
            {
                u.State.Kind = (EntityKind)r.U8();
                u.State.Species = r.U8();
            }
            if ((f & EntityFields.Position) != 0)
            {
                u.State.X = quantized ? NetQuant.Pos(r.I16()) : r.F32();
                u.State.Z = quantized ? NetQuant.Pos(r.I16()) : r.F32();
            }
            if ((f & EntityFields.Heading) != 0) u.State.Heading = quantized ? NetQuant.Heading(r.U8()) : r.F32();
            if ((f & EntityFields.Speed) != 0) u.State.Speed = quantized ? NetQuant.Speed(r.U8()) : r.F32();
            if ((f & EntityFields.State) != 0) u.State.State = r.U8();
            if ((f & EntityFields.Extra) != 0) u.State.Extra = r.U8();
            return u;
        }
    }
}
