namespace ChumCatch.Net
{
    /// <summary>
    /// Remembers which packet counters have been accepted: the highest one and a bitmap of the 256 below it. A
    /// counter seen before, or older than the window, is a replay (or a duplicate the network made) and is dropped;
    /// packets that come out of order within the window still pass. UDP reorders and duplicates, so "only greater
    /// than the last" would drop honest packets. Marked only after the tag has been checked, so a forged packet
    /// cannot move the window.
    /// </summary>
    public sealed class ReplayWindow
    {
        public const int Size = 256;
        readonly ulong[] _bits = new ulong[Size / 64];
        ulong _highest;
        bool _any;

        public ulong Highest => _highest;

        /// <summary>Would this counter be accepted? (Does not change anything.)</summary>
        public bool IsFresh(ulong counter)
        {
            if (!_any || counter > _highest) return true;
            if (_highest - counter >= Size) return false;
            return (_bits[(counter / 64) % (Size / 64)] & (1UL << (int)(counter % 64))) == 0;
        }

        public void Mark(ulong counter)
        {
            if (!_any)
            {
                _any = true;
                _highest = counter;
            }
            else if (counter > _highest)
            {
                ulong advance = counter - _highest;
                if (advance >= Size)
                {
                    for (int i = 0; i < _bits.Length; i++) _bits[i] = 0;
                }
                else
                {
                    for (ulong c = _highest + 1; c <= counter; c++) _bits[(c / 64) % (Size / 64)] &= ~(1UL << (int)(c % 64));
                }
                _highest = counter;
            }
            _bits[(counter / 64) % (Size / 64)] |= 1UL << (int)(counter % 64);
        }
    }
}
