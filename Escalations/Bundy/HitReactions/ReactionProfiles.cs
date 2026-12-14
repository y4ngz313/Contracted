// Adapted from the Procedural Hit Reactions System (IronSamiStudio), trimmed to what the
// Stranger's flinch uses: a random additive rotation offset with a hard-reset blend. The mod
// builds ReactionProfile instances with ScriptableObject.CreateInstance at runtime, so no asset
// bundle carries one.
using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy.HitReactions
{
    public class ReactionProfile : ScriptableObject
    {
        public enum HitAcceptance { IgnoreWhileActive, RestartTimer }

        /* ─────────────────── Timing ─────────────────── */
        [Header("Timing")]
        [Tooltip("How long the reaction pose is held (seconds).")]
        public float reactionDuration = 0.3f;

        [Tooltip("Blend-in speed (units/second).")]
        public float blendInSpeed = 5f;

        [Tooltip("Blend-out speed (units/second).")]
        public float blendOutSpeed = 5f;

        /* ──────────────── Blend Curve ──────────────── */
        [Header("Blend Curve")]
        public AnimationCurve blendCurve = AnimationCurve.EaseInOut(0, 0, 1, 1);

        /* ───────────────── Rotation ───────────────── */
        [Header("Rotation")]
        [Tooltip("Maximum random swing per axis, in degrees.")]
        public Vector3 rotationStrength = new Vector3(10, 10, 5);

        /* ─────────────── Hit Acceptance ─────────────── */
        [Header("Hit Acceptance")]
        public HitAcceptance hitAcceptance = HitAcceptance.IgnoreWhileActive;
    }
}
