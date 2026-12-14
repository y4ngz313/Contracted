using UnityEngine;

namespace Y4NGZCompany.Contracts.Survey
{
    internal struct SurveyTarget
    {
        internal string Label;
        internal Vector3 Position;
        internal float Radius;
        internal float FloorY => Position.y;
        internal ulong BeaconId;
        internal Vector3 DropPosition;
        internal bool Placed => BeaconId != ulong.MaxValue;
    }
}
