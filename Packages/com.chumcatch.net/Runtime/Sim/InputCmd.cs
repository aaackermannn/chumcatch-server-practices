using System;

namespace ChumCatch.Net
{
    [Flags]
    public enum InputButtons : byte
    {
        None = 0,
        Run = 1,
        Dash = 2,
    }

    /// <summary>
    /// One simulation step of player intent — what the client sends instead of a position. The direction is in the
    /// room's frame (x = east, z = north), already turned by the camera on the client, quantised to a signed byte per
    /// axis; its length (≤ 1) scales the walking speed.
    /// </summary>
    public struct InputCmd
    {
        /// <summary>Running number of the input; the server applies each number once, in order, and confirms the last one.</summary>
        public uint Seq;
        public sbyte MoveX;
        public sbyte MoveZ;
        public InputButtons Buttons;

        public bool Run => (Buttons & InputButtons.Run) != 0;
        public bool Dash => (Buttons & InputButtons.Dash) != 0;

        public static InputCmd From(uint seq, float x, float z, bool run, bool dash)
        {
            float len = (float)Math.Sqrt(x * x + z * z);
            if (len > 1f)
            {
                x /= len;
                z /= len;
            }
            return new InputCmd
            {
                Seq = seq,
                MoveX = (sbyte)Math.Round(x * 127f),
                MoveZ = (sbyte)Math.Round(z * 127f),
                Buttons = (run ? InputButtons.Run : 0) | (dash ? InputButtons.Dash : 0),
            };
        }

        public float X => MoveX / 127f;
        public float Z => MoveZ / 127f;
        public bool IsIdle => MoveX == 0 && MoveZ == 0 && Buttons == 0;

        public const int Size = 7;

        public void Write(PacketWriter w)
        {
            w.U32(Seq);
            w.I8(MoveX);
            w.I8(MoveZ);
            w.U8((byte)Buttons);
        }

        public static InputCmd Read(PacketReader r) => new InputCmd
        {
            Seq = r.U32(),
            MoveX = r.I8(),
            MoveZ = r.I8(),
            Buttons = (InputButtons)r.U8(),
        };
    }
}
