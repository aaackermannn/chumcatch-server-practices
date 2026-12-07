using System;
using System.Collections.Generic;

namespace ChumCatch.Realtime.Replication
{
    /// <summary>
    /// A uniform grid of square cells over the room: finding the objects near a catcher looks at the few cells the
    /// circle touches instead of every object in the room. Objects move between cells as they walk.
    /// </summary>
    public sealed class SpatialGrid
    {
        readonly float _cell;
        readonly Dictionary<long, List<ushort>> _cells = new Dictionary<long, List<ushort>>();

        public SpatialGrid(float cellSize) => _cell = cellSize;

        public float CellSize => _cell;
        /// <summary>Cells looked at by queries so far (for the profiler).</summary>
        public long CellsVisited { get; private set; }

        long Key(float x, float z)
        {
            long cx = (long)Math.Floor(x / _cell), cz = (long)Math.Floor(z / _cell);
            return (cx << 32) ^ (cz & 0xFFFFFFFFL);
        }

        public void Clear() => _cells.Clear();

        public void Insert(ushort id, float x, float z)
        {
            long key = Key(x, z);
            if (!_cells.TryGetValue(key, out var list)) _cells[key] = list = new List<ushort>();
            list.Add(id);
        }

        public void Move(ushort id, float fromX, float fromZ, float toX, float toZ)
        {
            long a = Key(fromX, fromZ), b = Key(toX, toZ);
            if (a == b) return;
            if (_cells.TryGetValue(a, out var list)) list.Remove(id);
            Insert(id, toX, toZ);
        }

        /// <summary>Adds the ids in every cell the circle touches (a superset: check the distance yourself).</summary>
        public void Query(float x, float z, float radius, List<ushort> into)
        {
            long x0 = (long)Math.Floor((x - radius) / _cell), x1 = (long)Math.Floor((x + radius) / _cell);
            long z0 = (long)Math.Floor((z - radius) / _cell), z1 = (long)Math.Floor((z + radius) / _cell);
            for (long cx = x0; cx <= x1; cx++)
            for (long cz = z0; cz <= z1; cz++)
            {
                CellsVisited++;
                if (_cells.TryGetValue((cx << 32) ^ (cz & 0xFFFFFFFFL), out var list)) into.AddRange(list);
            }
        }
    }
}
