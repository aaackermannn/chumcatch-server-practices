using System.Collections.Generic;

namespace ChumCatch.Net
{
    /// <summary>Where a joining catcher appears: next to the others (for a demo on two devices) or where they are.</summary>
    public enum SpawnMode : byte
    {
        NearOthers = 0,
        Here = 1,
    }

    public enum RejectReason : byte
    {
        Version = 1,
        Full = 2,
        /// <summary>This server talks only after a key exchange (practice 6) and the client came in the clear.</summary>
        Encryption = 3,
    }

    public struct HelloMsg
    {
        public ushort Version;
        public SpawnMode Spawn;
        public double Lat, Lng;
        public string Name;

        public void Write(PacketWriter w)
        {
            w.U16(Version);
            w.U8((byte)Spawn);
            w.F64(Lat);
            w.F64(Lng);
            w.Str(Name, 24);
        }

        public static HelloMsg Read(PacketReader r) => new HelloMsg
        {
            Version = r.U16(),
            Spawn = (SpawnMode)r.U8(),
            Lat = r.F64(),
            Lng = r.F64(),
            Name = r.Str(),
        };
    }

    public struct WelcomeMsg
    {
        public ushort PlayerId;
        public double OriginLat, OriginLng;
        public MotorRules Rules;
        public CatcherState Spawn;

        public void Write(PacketWriter w)
        {
            w.U16(PlayerId);
            w.F64(OriginLat);
            w.F64(OriginLng);
            Rules.Write(w);
            Spawn.Write(w);
        }

        public static WelcomeMsg Read(PacketReader r) => new WelcomeMsg
        {
            PlayerId = r.U16(),
            OriginLat = r.F64(),
            OriginLng = r.F64(),
            Rules = MotorRules.Read(r),
            Spawn = CatcherState.Read(r),
        };
    }

    /// <summary>
    /// The client's latest inputs, oldest first, repeated until the server confirms them, so a lost datagram costs
    /// nothing. <see cref="PredX"/>/<see cref="PredZ"/> is where the client thinks it stands after the last one: the
    /// server never uses it as a position, only compares it with its own result to log a divergence.
    /// It also carries what the client received (<see cref="AckSeq"/> and the 32 packets before it in
    /// <see cref="AckBits"/>), where its camera looks and which replication optimisations it wants.
    /// </summary>
    public struct MovementMsg
    {
        public uint ClientTimeMs;
        public float PredX, PredZ;
        public ushort AckSeq;
        public uint AckBits;
        public float ViewYaw;
        public ReplicationFlags Replication;
        public List<InputCmd> Inputs;

        public const int MaxInputs = 20;

        public void Write(PacketWriter w)
        {
            w.U32(ClientTimeMs);
            w.F32(PredX);
            w.F32(PredZ);
            w.U16(AckSeq);
            w.U32(AckBits);
            w.U8(NetQuant.Heading(ViewYaw));
            w.U8((byte)Replication);
            int n = Inputs.Count < MaxInputs ? Inputs.Count : MaxInputs;
            w.U8((byte)n);
            for (int i = Inputs.Count - n; i < Inputs.Count; i++) Inputs[i].Write(w);
        }

        public static MovementMsg Read(PacketReader r, List<InputCmd> into)
        {
            var m = new MovementMsg
            {
                ClientTimeMs = r.U32(),
                PredX = r.F32(),
                PredZ = r.F32(),
                AckSeq = r.U16(),
                AckBits = r.U32(),
                ViewYaw = NetQuant.Heading(r.U8()),
                Replication = (ReplicationFlags)r.U8(),
                Inputs = into,
            };
            into.Clear();
            int n = r.U8();
            if (n > MaxInputs) n = MaxInputs;
            for (int i = 0; i < n && !r.Failed; i++) into.Add(InputCmd.Read(r));
            return m;
        }
    }

    public struct RemoteSnapshot
    {
        public ushort Id;
        public float X, Z, Heading, Speed;
        public bool Dashing;

        public const int Size = 2 + 4 * 4 + 1;
        public const int QuantizedSize = 2 + 2 * 2 + 1 + 1 + 1;

        public void Write(PacketWriter w, bool quantized)
        {
            w.U16(Id);
            if (quantized)
            {
                w.I16(NetQuant.Pos(X));
                w.I16(NetQuant.Pos(Z));
                w.U8(NetQuant.Heading(Heading));
                w.U8(NetQuant.Speed(Speed));
            }
            else
            {
                w.F32(X);
                w.F32(Z);
                w.F32(Heading);
                w.F32(Speed);
            }
            w.U8((byte)(Dashing ? 1 : 0));
        }

        public static RemoteSnapshot Read(PacketReader r, bool quantized)
        {
            var s = new RemoteSnapshot { Id = r.U16() };
            if (quantized)
            {
                s.X = NetQuant.Pos(r.I16());
                s.Z = NetQuant.Pos(r.I16());
                s.Heading = NetQuant.Heading(r.U8());
                s.Speed = NetQuant.Speed(r.U8());
            }
            else
            {
                s.X = r.F32();
                s.Z = r.F32();
                s.Heading = r.F32();
                s.Speed = r.F32();
            }
            s.Dashing = (r.U8() & 1) != 0;
            return s;
        }
    }

    /// <summary>
    /// The authoritative answer: the receiving catcher's own state after input <see cref="LastInputSeq"/>, the
    /// verdict on its latest dash, and every other catcher in the room.
    /// </summary>
    public struct StateMsg
    {
        public uint ServerTimeMs;
        /// <summary>The client time of the newest input packet the server had, and how long ago it came: the round trip.</summary>
        public uint EchoClientTimeMs;
        public ushort HoldMs;
        public uint LastInputSeq;
        public CatcherState Self;
        public uint LastDashSeq;
        public DashVerdict LastDashVerdict;
        /// <summary>The server saw the client's claimed position disagree with its own (diagnostics only).</summary>
        public bool Diverged;
        /// <summary>The other catchers come quantised (<see cref="ReplicationFlags.Quantize"/>).</summary>
        public bool Quantized;
        public List<RemoteSnapshot> Others;

        public void Write(PacketWriter w)
        {
            w.U32(ServerTimeMs);
            w.U32(EchoClientTimeMs);
            w.U16(HoldMs);
            w.U32(LastInputSeq);
            Self.Write(w);
            w.U32(LastDashSeq);
            w.U8((byte)LastDashVerdict);
            w.U8((byte)((Diverged ? 1 : 0) | (Quantized ? 2 : 0)));
            int n = 0;
            int size = Quantized ? RemoteSnapshot.QuantizedSize : RemoteSnapshot.Size;
            if (Others != null)
                n = System.Math.Min(Others.Count, System.Math.Min(255, (w.Remaining - 1) / size));
            w.U8((byte)n);
            for (int i = 0; i < n; i++) Others[i].Write(w, Quantized);
        }

        public static StateMsg Read(PacketReader r, List<RemoteSnapshot> into)
        {
            var m = new StateMsg
            {
                ServerTimeMs = r.U32(),
                EchoClientTimeMs = r.U32(),
                HoldMs = r.U16(),
                LastInputSeq = r.U32(),
                Self = CatcherState.Read(r),
                LastDashSeq = r.U32(),
                LastDashVerdict = (DashVerdict)r.U8(),
                Others = into,
            };
            byte flags = r.U8();
            m.Diverged = (flags & 1) != 0;
            m.Quantized = (flags & 2) != 0;
            into.Clear();
            int n = r.U8();
            for (int i = 0; i < n && !r.Failed; i++) into.Add(RemoteSnapshot.Read(r, m.Quantized));
            return m;
        }
    }
}
