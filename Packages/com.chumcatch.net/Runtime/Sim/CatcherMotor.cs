using System;

namespace ChumCatch.Net
{
    /// <summary>
    /// One step of a catcher's movement. The same function runs on the client (prediction, and replaying inputs
    /// after a correction) and on the server (the authoritative result), which is what lets the client move at once
    /// without waiting and still end up where the server says.
    /// The dash is checked here too: on the server a refused dash simply does not happen; the verdict says why.
    /// </summary>
    public static class CatcherMotor
    {
        public static DashVerdict Step(ref CatcherState s, InputCmd input, in MotorRules rules)
        {
            float dt = rules.Dt;
            s.Tick++;
            float mx = input.X, mz = input.Z;
            float len = (float)Math.Sqrt(mx * mx + mz * mz);
            if (len > 1f)
            {
                mx /= len;
                mz /= len;
                len = 1f;
            }

            var verdict = DashVerdict.None;
            if (input.Dash)
            {
                verdict = CheckDash(s, rules);
                if (verdict == DashVerdict.Accepted)
                {
                    s.DashUntil = s.Tick + (uint)rules.DashTicks;
                    s.DashReadyAt = s.Tick + (uint)rules.DashCooldownTicks;
                    s.Stamina -= rules.DashStaminaCost;
                    if (len >= 0.2f)
                    {
                        s.DashDirX = mx / len;
                        s.DashDirZ = mz / len;
                    }
                    else
                    {
                        // Standing still: the dash goes where the catcher faces (the heading is part of the state,
                        // so the client and the server agree on it).
                        double h = s.Heading * Math.PI / 180.0;
                        s.DashDirX = (float)Math.Sin(h);
                        s.DashDirZ = (float)Math.Cos(h);
                    }
                }
            }

            float vx, vz;
            if (s.Dashing)
            {
                vx = s.DashDirX * rules.DashSpeed;
                vz = s.DashDirZ * rules.DashSpeed;
            }
            else
            {
                float speed = (input.Run ? rules.RunSpeed : rules.WalkSpeed) * len;
                vx = len > 0 ? mx / len * speed : 0;
                vz = len > 0 ? mz / len * speed : 0;
                s.Stamina = Math.Min(rules.StaminaMax, s.Stamina + rules.StaminaRegen * dt);
            }

            float nx = s.X + vx * dt, nz = s.Z + vz * dt;
            // The room's edge is a wall: slide along it rather than pass.
            float r2 = nx * nx + nz * nz;
            if (r2 > rules.RoomRadius * rules.RoomRadius)
            {
                float k = rules.RoomRadius / (float)Math.Sqrt(r2);
                nx *= k;
                nz *= k;
            }
            float dx = nx - s.X, dz = nz - s.Z;
            s.Speed = (float)Math.Sqrt(dx * dx + dz * dz) / dt;
            s.X = nx;
            s.Z = nz;
            if (dx * dx + dz * dz > 1e-8f) s.Heading = (float)(Math.Atan2(dx, dz) * 180.0 / Math.PI + 360.0) % 360f;
            return verdict;
        }

        /// <summary>What the server checks before a dash: not already in one, the cooldown over, stamina left.</summary>
        public static DashVerdict CheckDash(in CatcherState s, in MotorRules rules)
        {
            if (s.Dashing) return DashVerdict.AlreadyDashing;
            if (s.Tick < s.DashReadyAt) return DashVerdict.Cooldown;
            if (s.Stamina < rules.DashStaminaCost) return DashVerdict.NoStamina;
            return DashVerdict.Accepted;
        }

        /// <summary>How far apart two states are for reconciliation: position, plus a mismatch in the dash timers.</summary>
        public static float Error(in CatcherState a, in CatcherState b)
        {
            float dx = a.X - b.X, dz = a.Z - b.Z;
            float e = (float)Math.Sqrt(dx * dx + dz * dz);
            if (a.DashUntil != b.DashUntil || a.DashReadyAt != b.DashReadyAt) e = Math.Max(e, 1f);
            if (Math.Abs(a.Stamina - b.Stamina) > 1f) e = Math.Max(e, 0.5f);
            return e;
        }
    }
}
