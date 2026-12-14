namespace Y4NGZCompany.Escalations.Bundy;

/// <summary>#1746 SP7: the configured pair offset is authored for a human-scale attacker.</summary>
internal static class BundyFinisherPairFrame
{
    internal static float ResolveRigScale(float lossyScaleX)
    {
        return !float.IsNaN(lossyScaleX) && !float.IsInfinity(lossyScaleX) &&
            lossyScaleX >= 0.25f && lossyScaleX <= 4f
            ? lossyScaleX
            : 1f;
    }

    internal static (float X, float Y, float Z) ScalePlanar(float x, float y, float z, float rigScale)
    {
        return (x * rigScale, y, z * rigScale);
    }
}
