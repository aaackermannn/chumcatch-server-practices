using System;

namespace ChumCatch.Net
{
    /// <summary>
    /// What the debug panel shows about the connection: round trip, traffic, loss, corrections and the delay between
    /// a key press and the catcher's reaction — the numbers the prediction experiments are about.
    /// </summary>
    public sealed class NetStats
    {
        public const int HistorySize = 120;

        /// <summary>Round trips, oldest first once the ring is full (<see cref="RttAt"/>).</summary>
        readonly float[] _rtt = new float[HistorySize];
        int _rttCount, _rttNext;

        public float RttMs { get; private set; }
        public float RttSmoothedMs { get; private set; }
        public float JitterMs { get; private set; }

        public float BytesOutPerSec { get; private set; }
        public float BytesInPerSec { get; private set; }
        public float PacketsOutPerSec { get; private set; }
        public float PacketsInPerSec { get; private set; }
        public long BytesOutTotal { get; private set; }
        public long BytesInTotal { get; private set; }
        /// <summary>Of <see cref="BytesInPerSec"/>: the room's objects (WORLD packets) and the catchers' states (STATE).</summary>
        public float WorldBytesInPerSec { get; private set; }
        public float StateBytesInPerSec { get; private set; }
        public long WorldBytesInTotal { get; private set; }

        /// <summary>Share of the server's packets that never arrived, over the last few seconds, percent.</summary>
        public float LossPercent { get; private set; }

        public int Corrections { get; internal set; }
        public float LastCorrectionM { get; internal set; }
        public double LastCorrectionAtMs { get; internal set; } = -1;
        public int PendingInputs { get; internal set; }
        public int ReplayedInputs { get; internal set; }

        /// <summary>Key press → the catcher visibly dashing on this screen.</summary>
        public float DashReactionMs { get; internal set; } = -1;
        /// <summary>Key press → the server's verdict on the dash arriving here.</summary>
        public float DashConfirmMs { get; internal set; } = -1;
        /// <summary>Starting to walk → the catcher visibly moving on this screen.</summary>
        public float MoveReactionMs { get; internal set; } = -1;

        public int RttSamples => _rttCount;

        public float RttAt(int i) => _rtt[(_rttNext - _rttCount + i + HistorySize) % HistorySize];

        double _windowStart = -1;
        long _winBytesOut, _winBytesIn, _winPktOut, _winPktIn, _winWorld, _winState;
        int _expectedStates, _receivedStates;
        ushort _lastStateSeq;
        bool _haveStateSeq;

        internal void Sent(int bytes)
        {
            _winBytesOut += bytes;
            _winPktOut++;
            BytesOutTotal += bytes;
        }

        internal void Received(int bytes)
        {
            _winBytesIn += bytes;
            _winPktIn++;
            BytesInTotal += bytes;
        }

        internal void ReceivedWorld(int bytes)
        {
            _winWorld += bytes;
            WorldBytesInTotal += bytes;
        }

        internal void ReceivedState(int bytes) => _winState += bytes;

        internal void StateSeq(ushort seq)
        {
            if (_haveStateSeq)
            {
                int gap = (ushort)(seq - _lastStateSeq);
                if (gap == 0) return; // a duplicate
                if (gap > 1000)
                {
                    // Late, overtaken by a newer packet: it was counted as missing when the gap opened, but it came.
                    _receivedStates++;
                    return;
                }
                _expectedStates += gap;
            }
            else
            {
                _expectedStates++;
            }
            _receivedStates++;
            _lastStateSeq = seq;
            _haveStateSeq = true;
        }

        internal void Rtt(float ms)
        {
            if (ms < 0) return;
            JitterMs += (Math.Abs(ms - RttMs) - JitterMs) / 16f;
            RttMs = ms;
            RttSmoothedMs = _rttCount == 0 ? ms : RttSmoothedMs + (ms - RttSmoothedMs) * 0.15f;
            _rtt[_rttNext] = ms;
            _rttNext = (_rttNext + 1) % HistorySize;
            if (_rttCount < HistorySize) _rttCount++;
        }

        internal void Tick(double nowMs)
        {
            if (_windowStart < 0) _windowStart = nowMs;
            double span = nowMs - _windowStart;
            if (span < 1000) return;
            float k = (float)(1000.0 / span);
            BytesOutPerSec = _winBytesOut * k;
            BytesInPerSec = _winBytesIn * k;
            PacketsOutPerSec = _winPktOut * k;
            PacketsInPerSec = _winPktIn * k;
            WorldBytesInPerSec = _winWorld * k;
            StateBytesInPerSec = _winState * k;
            _winBytesOut = _winBytesIn = _winPktOut = _winPktIn = _winWorld = _winState = 0;
            _windowStart = nowMs;
            // About five seconds of packets: over one second (20 packets) a 5 % loss reads anywhere from 0 to 15 %.
            if (_expectedStates >= 100)
            {
                LossPercent = 100f * Math.Max(0, _expectedStates - _receivedStates) / _expectedStates;
                _expectedStates = _receivedStates = 0;
            }
        }

        internal void Reset()
        {
            _rttCount = _rttNext = 0;
            RttMs = RttSmoothedMs = JitterMs = 0;
            BytesOutPerSec = BytesInPerSec = PacketsOutPerSec = PacketsInPerSec = 0;
            WorldBytesInPerSec = StateBytesInPerSec = 0;
            WorldBytesInTotal = 0;
            _winWorld = _winState = 0;
            LossPercent = 0;
            Corrections = 0;
            LastCorrectionM = 0;
            LastCorrectionAtMs = -1;
            PendingInputs = ReplayedInputs = 0;
            DashReactionMs = DashConfirmMs = MoveReactionMs = -1;
            _windowStart = -1;
            _haveStateSeq = false;
            _expectedStates = _receivedStates = 0;
        }
    }
}
