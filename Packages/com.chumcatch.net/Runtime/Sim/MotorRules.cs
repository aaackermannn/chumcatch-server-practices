namespace ChumCatch.Net
{
    /// <summary>
    /// The movement rules of a catcher in a real-time room. The server owns them and sends them in
    /// <see cref="PacketType.Welcome"/>, so a client cannot quietly loosen them — a client that does (the debug panel's
    /// cheats) only predicts wrongly and gets corrected.
    /// </summary>
    public struct MotorRules
    {
        /// <summary>Simulation steps per second; one input is one step.</summary>
        public int TickRate;
        public float WalkSpeed;
        public float RunSpeed;
        public float DashSpeed;
        /// <summary>How many steps a dash lasts.</summary>
        public int DashTicks;
        /// <summary>Steps from the start of one dash to the earliest next one.</summary>
        public int DashCooldownTicks;
        public float StaminaMax;
        public float DashStaminaCost;
        /// <summary>Stamina regained per second.</summary>
        public float StaminaRegen;
        /// <summary>The room is a disc of this radius around its origin; its edge is a wall.</summary>
        public float RoomRadius;

        public float Dt => 1f / TickRate;

        public static MotorRules Default => new MotorRules
        {
            TickRate = 30,
            WalkSpeed = 3f,
            RunSpeed = 7f,
            DashSpeed = 20f,
            DashTicks = 9,           // 0.3 s → 6 m
            DashCooldownTicks = 90,  // 3 s
            StaminaMax = 100f,
            DashStaminaCost = 40f,
            StaminaRegen = 10f,
            RoomRadius = 600f,
        };

        public void Write(PacketWriter w)
        {
            w.U8((byte)TickRate);
            w.F32(WalkSpeed);
            w.F32(RunSpeed);
            w.F32(DashSpeed);
            w.U16((ushort)DashTicks);
            w.U16((ushort)DashCooldownTicks);
            w.F32(StaminaMax);
            w.F32(DashStaminaCost);
            w.F32(StaminaRegen);
            w.F32(RoomRadius);
        }

        public static MotorRules Read(PacketReader r) => new MotorRules
        {
            TickRate = r.U8(),
            WalkSpeed = r.F32(),
            RunSpeed = r.F32(),
            DashSpeed = r.F32(),
            DashTicks = r.U16(),
            DashCooldownTicks = r.U16(),
            StaminaMax = r.F32(),
            DashStaminaCost = r.F32(),
            StaminaRegen = r.F32(),
            RoomRadius = r.F32(),
        };
    }
}
