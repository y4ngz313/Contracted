// Adapted from the Procedural Hit Reactions System (IronSamiStudio), trimmed to what the
// Stranger's flinch uses: one bone, a random additive rotation offset, no animator layer
// weight. The additive LateUpdate offset is the whole mechanism; layer weights are never driven
// because layer 1 on Bundy's controller is the lunge override layer.
using UnityEngine;

namespace Y4NGZCompany.Escalations.Bundy.HitReactions
{
    /// <summary>
    /// Drives one bone's reaction pose, using data from a ReactionProfile.
    /// </summary>
    public class BodyPartReactor : MonoBehaviour
    {
        /* ─────────────────────────── Inspector ─────────────────────────── */

        [Header("References")]
        public Transform bone;

        [Header("Reaction Profile")]
        public ReactionProfile profile;

        [Header("Per-Bone Multipliers")]
        [Tooltip("0.5 = half strength / speed,  2 = double,  0 = mute")]
        [Range(0f, 3f)] public float intensityMultiplier = 1f;

        [Tooltip("Scales reactionDuration from the profile")]
        [Range(0.1f, 3f)] public float durationMultiplier = 1f;

        /* ─────────────────────────── Internals ─────────────────────────── */

        float      timer;
        float      weight;
        bool       baselineCaptured;
        Quaternion origRot;
        Quaternion deltaRot;

        /* ─────────────────────────── Runtime ─────────────────────────── */

        void Start()
        {
            if (!baselineCaptured)
                CaptureBaseline();
        }

        /// <summary>
        /// Samples the bone's rest rotation. Must run before the first React(): a reactor built at
        /// runtime and hit on the same frame has not had Start run, so origRot would still be the
        /// default all-zero quaternion and every offset derived from it would come out NaN. The
        /// baseline cancels out of deltaRot, so WHICH animated frame it samples does not matter;
        /// that it is a valid quaternion does.
        /// </summary>
        public void CaptureBaseline()
        {
            if (bone == null)
                return;

            origRot = bone.localRotation;
            baselineCaptured = true;
        }

        void Update()
        {
            if (profile == null)
                return;

            float intensity = Mathf.Max(0f, intensityMultiplier);
            float blendIn = profile.blendInSpeed * intensity;

            // blend weight in / out
            if (timer > 0f)
            {
                timer -= Time.deltaTime;
                weight = Mathf.MoveTowards(weight, 1f, blendIn * Time.deltaTime);
            }
            else
            {
                weight = Mathf.MoveTowards(weight, 0f, profile.blendOutSpeed * Time.deltaTime);
            }
        }

        /* ─────────────────────────── Public API ─────────────────────────── */

        public void React()
        {
            if (bone == null || profile == null) return;
            if (!baselineCaptured) CaptureBaseline();

            if (profile.hitAcceptance == ReactionProfile.HitAcceptance.IgnoreWhileActive &&
                timer > 0f)
                return;

            float intensity = Mathf.Max(0f, intensityMultiplier);

            timer = profile.reactionDuration * durationMultiplier;
            weight = 0f;

            Vector3 r = new Vector3(
                Random.Range(-profile.rotationStrength.x * intensity, profile.rotationStrength.x * intensity),
                Random.Range(-profile.rotationStrength.y * intensity, profile.rotationStrength.y * intensity),
                Random.Range(-profile.rotationStrength.z * intensity, profile.rotationStrength.z * intensity)
            );
            Quaternion targetRot = Quaternion.Euler(r) * origRot;
            deltaRot = targetRot * Quaternion.Inverse(origRot);
        }

        void LateUpdate()
        {
            if (bone == null || profile == null) return;
            float w = profile.blendCurve.Evaluate(weight);
            if (w <= 0f) return;

            Quaternion rOff = Quaternion.Slerp(Quaternion.identity, deltaRot, w);
            bone.localRotation *= rOff;
        }
    }
}
