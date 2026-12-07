using System;

namespace ChumCatch.Net
{
    /// <summary>
    /// Latitude/longitude ↔ metres east and north of the room's origin. A flat projection is exact enough over a
    /// room of a few hundred metres.
    /// </summary>
    public readonly struct RoomFrame
    {
        const double EarthRadiusM = 6371008.8;
        const double DegToRad = Math.PI / 180.0;

        public readonly double OriginLat;
        public readonly double OriginLng;
        readonly double _cosLat;

        public RoomFrame(double originLat, double originLng)
        {
            OriginLat = originLat;
            OriginLng = originLng;
            _cosLat = Math.Cos(originLat * DegToRad);
        }

        public void ToLocal(double lat, double lng, out float x, out float z)
        {
            x = (float)((lng - OriginLng) * DegToRad * EarthRadiusM * _cosLat);
            z = (float)((lat - OriginLat) * DegToRad * EarthRadiusM);
        }

        public void ToGeo(float x, float z, out double lat, out double lng)
        {
            lat = OriginLat + z / EarthRadiusM / DegToRad;
            lng = OriginLng + x / (EarthRadiusM * _cosLat) / DegToRad;
        }
    }
}
