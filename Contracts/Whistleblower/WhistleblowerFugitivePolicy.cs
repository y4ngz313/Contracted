using System;

namespace Y4NGZCompany.Contracts.Whistleblower
{
    // Shared by the live route planner and headless geometry regression checks.
    internal static class WhistleblowerFugitivePolicy
    {
        internal const float PlayerClearance = 1.8f;
        internal const float AssessmentSeconds = 0.65f;
        internal const float SecureSeconds = 2f;
        internal const float PulseSeconds = 0.25f;
        internal const float HoldTimeout = 0.85f;

        internal static int EscapeLimit(char risk) => risk == 'A' || risk == 'S' ? 2 : 1;

        // A finish message alone cannot start a hold. Check the sender's progress
        // against the server clock, including gaps between progress messages.
        internal struct Hold
        {
            private double _start;
            private double _last;
            private bool _started;

            internal bool Live(double now) => _started && now >= _last && now - _last <= HoldTimeout;

            internal bool Advance(double now, bool finish)
            {
                if (!Live(now))
                {
                    _started = !finish;
                    _start = _last = now;
                    return false;
                }
                _last = now;
                // The vanilla fill already includes one frame at the first pulse.
                return finish && now - _start >= SecureSeconds - 0.15f;
            }
        }

        internal const float StuckSeconds = 1.5f;

        // #1702 S14: contact is frame 13 (left) or 11 (right) of the 24-frame, 0.800 s, 30 Hz
        // punch clips, the sample with the punching hand furthest ahead of the hips
        // (docs/assets/40-whistleblower-vanilla-rig.md).
        internal static float PunchContactTime(bool left, float sourceDuration, float playbackRate)
            => sourceDuration * (left ? 13f / 24f : 11f / 24f) / playbackRate;

        internal static bool SegmentClearsPlayer(
            float ax, float ay, float az, float bx, float by, float bz,
            float px, float py, float pz)
        {
            float dx = bx - ax, dz = bz - az;
            float lengthSquared = dx * dx + dz * dz;
            float t = lengthSquared > 0.0001f
                ? Math.Max(0f, Math.Min(1f, ((px - ax) * dx + (pz - az) * dz) / lengthSquared))
                : 0f;
            if (Math.Abs(ay + (by - ay) * t - py) > 1.75f)
                return true;
            float startSquared = (px - ax) * (px - ax) + (pz - az) * (pz - az);
            float cx = ax + dx * t - px, cz = az + dz * t - pz;
            float closestSquared = cx * cx + cz * cz;
            float clearanceSquared = PlayerClearance * PlayerClearance;
            // Starting within reach must not trap him by definition: moving away or
            // tangentially is allowed, but a path through the nearby player is not.
            return closestSquared + 0.0001f >= Math.Min(clearanceSquared, startSquared);
        }
    }
}
