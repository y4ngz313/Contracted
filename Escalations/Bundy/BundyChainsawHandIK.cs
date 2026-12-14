using System;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Escalations.Bundy.AI;

namespace Y4NGZCompany.Escalations.Bundy;

public class BundyChainsawHandIK : MonoBehaviour
{
    public static bool DiagnosticDisableAllIK = false;

    public Animator animator;
    public Transform rightHandTarget;
    public Transform chainsawProp;
    public bool disableBasicAttackIK = BundyHandIkPolicy.DisableBasicAttackIk;
    [Range(0f, 1f)] public float rightHandPositionWeight = BundyHandIkPolicy.DefaultLocomotionPositionWeight;
    [Range(0f, 1f)] public float rightHandRotationWeight = 0f;
    [Range(0f, 1f)] public float basicAttackPositionWeight = BundyHandIkPolicy.DefaultBasicAttackPositionWeight;
    [Range(0f, 1f)] public float basicAttackRotationWeight = 0f;
    [Range(0f, 1f)] public float basicAttackPeakPositionWeight = BundyHandIkPolicy.DefaultBasicAttackPeakPositionWeight;
    [Range(0f, 1f)] public float basicAttackPeakRotationWeight = 0f;
    public float basicAttackBlendSeconds = 0.12f;
    public bool stateGatedIK = true;
    [Header("Canonical generic rig")]
    public bool genericTwoBoneGrip = BundyHandIkPolicy.DefaultGenericTwoBoneGripEnabled;
    public bool overrideAnimatedRightHandTarget = false;
    public Vector3 rightHandTargetLocalAnchor = new Vector3(0.0689f, 0.1238f, -0.2321f);

    // Fallback head look axis for the canonical generic rig when rest-pose calibration is unavailable.
    private static readonly Vector3 HeadLocalLookAxis =
        new Vector3(0.02f, -1f, 0f).normalized;

    private const float HeadAimMovementSpeedThreshold = 0.1f;

    [SerializeField] private bool _restPoseCaptured;
    [SerializeField] private bool _hasSpineReferenceFrame;
    [SerializeField] private Vector3 _spineLocalForward = Vector3.forward;
    [SerializeField] private Vector3 _spineLocalUp = Vector3.up;
    [SerializeField] private bool _hasHeadLookAxis;
    [SerializeField] private Vector3 _headLocalLookAxis = new Vector3(0.02f, -1f, 0f);

    [SerializeField] private bool _hasLeftUpperTwistRest;
    [SerializeField] private Quaternion _leftUpperArmRestLocalRot = Quaternion.identity;
    [SerializeField] private Quaternion _leftUpperArmTwistRestLocalRot = Quaternion.identity;
    [SerializeField] private Vector3 _leftUpperArmLocalAxis = Vector3.left;

    [SerializeField] private bool _hasRightUpperTwistRest;
    [SerializeField] private Quaternion _rightUpperArmRestLocalRot = Quaternion.identity;
    [SerializeField] private Quaternion _rightUpperArmTwistRestLocalRot = Quaternion.identity;
    [SerializeField] private Vector3 _rightUpperArmLocalAxis = Vector3.right;

    [SerializeField] private bool _hasLeftForearmTwistRest;
    [SerializeField] private Quaternion _leftHandRestLocalRot = Quaternion.identity;
    [SerializeField] private Quaternion _leftLowerArmTwistRestLocalRot = Quaternion.identity;
    [SerializeField] private Vector3 _leftForearmLocalAxis = Vector3.left;

    [SerializeField] private bool _hasRightForearmTwistRest;
    [SerializeField] private Quaternion _rightHandRestLocalRot = Quaternion.identity;
    [SerializeField] private Quaternion _rightLowerArmTwistRestLocalRot = Quaternion.identity;
    [SerializeField] private Vector3 _rightForearmLocalAxis = Vector3.right;

    private bool _warnedMissingSetup;
    private bool _rigBonesResolved;
    private Transform _spine03Bone;
    private Transform _neckBone;
    private Transform _headBone;
    private Transform _leftUpperArmBone;
    private Transform _leftUpperArmTwistBone;
    private Transform _leftLowerArmBone;
    private Transform _leftLowerArmTwistBone;
    private Transform _leftHandBone;
    private Transform _rightUpperArmBone;
    private Transform _rightUpperArmTwistBone;
    private Transform _rightLowerArmBone;
    private Transform _rightLowerArmTwistBone;
    private Transform _rightHandBone;

    private BundyAIBase _ai;
    private UnityEngine.AI.NavMeshAgent _agent;
    private BundyHeadAimState _headAimState;

    // Frame-count cache for ResolveCurrentIkCategory: queried multiple times per frame while
    // GetCurrentAnimatorClipInfo allocates.
    private int _ikCategoryFrame = -1;
    private BundyHandIkCategory _ikCategoryCached = BundyHandIkCategory.None;
    private bool _loggedDisabled;
    private float _basicAttackIkBlend;

    private void Reset()
    {
        animator = GetComponent<Animator>();
    }

    private void Awake()
    {
        if (animator == null)
            animator = GetComponent<Animator>();
        if (rightHandTarget == null)
            rightHandTarget = FindChildRecursive(transform, "BundyChainsaw_RightHandIKTarget");
        ResolveChainsawProp();
        ResolveRigBones();
        if (!_restPoseCaptured)
            CaptureRestPoseFromRig();
    }

    private void OnDisable()
    {
        _headAimState.Reset();
        _basicAttackIkBlend = 0f;
        RestoreTwistBonesToRest();
    }

    /// <summary>
    /// Captures bind/rest local rotations and limb axes from the unposed rig prefab (or at Awake
    /// before Animator mutates bone transforms) so arm twist drivers and spine-relative head aim
    /// operate against non-identity UE bone frames cleanly.
    /// </summary>
    internal void CaptureRestPoseFromRig()
    {
        if (animator == null)
            animator = GetComponent<Animator>();
        _rigBonesResolved = false;
        ResolveRigBones();

        _hasSpineReferenceFrame = false;
        Transform spineRef = _spine03Bone != null ? _spine03Bone : _neckBone;
        if (spineRef != null && animator != null)
        {
            Quaternion invSpine = Quaternion.Inverse(spineRef.rotation);
            Vector3 localFwd = invSpine * animator.transform.forward;
            Vector3 localUp = invSpine * animator.transform.up;
            if (localFwd.sqrMagnitude > 1e-6f && localUp.sqrMagnitude > 1e-6f)
            {
                localFwd.Normalize();
                localUp -= localFwd * Vector3.Dot(localUp, localFwd);
                if (localUp.sqrMagnitude > 1e-6f)
                {
                    _spineLocalForward = localFwd;
                    _spineLocalUp = localUp.normalized;
                    _hasSpineReferenceFrame = true;
                }
            }
        }

        _hasHeadLookAxis = false;
        if (_headBone != null && animator != null)
        {
            Vector3 localLook = Quaternion.Inverse(_headBone.rotation) * animator.transform.forward;
            if (localLook.sqrMagnitude > 1e-6f)
            {
                _headLocalLookAxis = localLook.normalized;
                _hasHeadLookAxis = true;
            }
        }

        _hasLeftUpperTwistRest = CaptureUpperArmTwistRest(
            _leftUpperArmBone,
            _leftUpperArmTwistBone,
            _leftLowerArmBone,
            out _leftUpperArmRestLocalRot,
            out _leftUpperArmTwistRestLocalRot,
            out _leftUpperArmLocalAxis);

        _hasRightUpperTwistRest = CaptureUpperArmTwistRest(
            _rightUpperArmBone,
            _rightUpperArmTwistBone,
            _rightLowerArmBone,
            out _rightUpperArmRestLocalRot,
            out _rightUpperArmTwistRestLocalRot,
            out _rightUpperArmLocalAxis);

        _hasLeftForearmTwistRest = CaptureForearmTwistRest(
            _leftLowerArmBone,
            _leftHandBone,
            _leftLowerArmTwistBone,
            out _leftHandRestLocalRot,
            out _leftLowerArmTwistRestLocalRot,
            out _leftForearmLocalAxis);

        _hasRightForearmTwistRest = CaptureForearmTwistRest(
            _rightLowerArmBone,
            _rightHandBone,
            _rightLowerArmTwistBone,
            out _rightHandRestLocalRot,
            out _rightLowerArmTwistRestLocalRot,
            out _rightForearmLocalAxis);

        _restPoseCaptured = _hasSpineReferenceFrame ||
            _hasHeadLookAxis ||
            _hasLeftUpperTwistRest ||
            _hasRightUpperTwistRest ||
            _hasLeftForearmTwistRest ||
            _hasRightForearmTwistRest;
    }

    private static bool CaptureUpperArmTwistRest(
        Transform upperArm,
        Transform upperArmTwist,
        Transform lowerArm,
        out Quaternion upperRestLocalRot,
        out Quaternion twistRestLocalRot,
        out Vector3 upperLocalAxis)
    {
        upperRestLocalRot = Quaternion.identity;
        twistRestLocalRot = Quaternion.identity;
        upperLocalAxis = Vector3.right;

        if (upperArm == null || upperArmTwist == null || lowerArm == null)
            return false;
        if (lowerArm.parent != upperArm || upperArmTwist.parent != upperArm)
            return false;

        Vector3 offset = lowerArm.localPosition;
        if (offset.sqrMagnitude < 1e-8f)
            return false;

        upperRestLocalRot = upperArm.localRotation;
        twistRestLocalRot = upperArmTwist.localRotation;
        upperLocalAxis = offset.normalized;
        return true;
    }

    private static bool CaptureForearmTwistRest(
        Transform lowerArm,
        Transform hand,
        Transform lowerArmTwist,
        out Quaternion handRestLocalRot,
        out Quaternion twistRestLocalRot,
        out Vector3 forearmLocalAxis)
    {
        handRestLocalRot = Quaternion.identity;
        twistRestLocalRot = Quaternion.identity;
        forearmLocalAxis = Vector3.right;

        if (lowerArm == null || hand == null || lowerArmTwist == null)
            return false;
        if (hand.parent != lowerArm || lowerArmTwist.parent != lowerArm)
            return false;

        Vector3 offset = hand.localPosition;
        if (offset.sqrMagnitude < 1e-8f)
            return false;

        handRestLocalRot = hand.localRotation;
        twistRestLocalRot = lowerArmTwist.localRotation;
        forearmLocalAxis = offset.normalized;
        return true;
    }

    private void RestoreTwistBonesToRest()
    {
        if (_hasLeftUpperTwistRest && _leftUpperArmTwistBone != null)
            _leftUpperArmTwistBone.localRotation = _leftUpperArmTwistRestLocalRot;
        if (_hasRightUpperTwistRest && _rightUpperArmTwistBone != null)
            _rightUpperArmTwistBone.localRotation = _rightUpperArmTwistRestLocalRot;
        if (_hasLeftForearmTwistRest && _leftLowerArmTwistBone != null)
            _leftLowerArmTwistBone.localRotation = _leftLowerArmTwistRestLocalRot;
        if (_hasRightForearmTwistRest && _rightLowerArmTwistBone != null)
            _rightLowerArmTwistBone.localRotation = _rightLowerArmTwistRestLocalRot;
    }

    private void ResolveAiAndAgent()
    {
        if (_ai == null)
            _ai = GetComponentInParent<BundyAIBase>();
        if (_agent == null && _ai != null)
            _agent = _ai.GetComponent<UnityEngine.AI.NavMeshAgent>();
    }

    private void ResolveRigBones()
    {
        if (_rigBonesResolved || animator == null)
            return;

        Transform canonicalArmature = FindChildRecursive(animator.transform, "Armature");
        Transform searchRoot = canonicalArmature != null ? canonicalArmature : animator.transform;

        _spine03Bone = FindChildRecursive(searchRoot, "spine_03");
        _neckBone = FindChildRecursive(searchRoot, "neck_01");
        _headBone = FindChildRecursive(searchRoot, "head");

        if (animator.avatar != null && animator.avatar.isHuman)
        {
            if (_spine03Bone == null)
                _spine03Bone = animator.GetBoneTransform(HumanBodyBones.UpperChest)
                    ?? animator.GetBoneTransform(HumanBodyBones.Chest);
            if (_neckBone == null)
                _neckBone = animator.GetBoneTransform(HumanBodyBones.Neck);
            if (_headBone == null)
                _headBone = animator.GetBoneTransform(HumanBodyBones.Head);
        }

        if (canonicalArmature != null)
        {
            _leftUpperArmBone = FindChildRecursive(canonicalArmature, "upperarm_l");
            _leftUpperArmTwistBone = FindChildRecursive(canonicalArmature, "upperarm_twist_01_l");
            _leftLowerArmBone = FindChildRecursive(canonicalArmature, "lowerarm_l");
            _leftLowerArmTwistBone = FindChildRecursive(canonicalArmature, "lowerarm_twist_01_l");
            _leftHandBone = FindChildRecursive(canonicalArmature, "hand_l");

            _rightUpperArmBone = FindChildRecursive(canonicalArmature, "upperarm_r");
            _rightUpperArmTwistBone = FindChildRecursive(canonicalArmature, "upperarm_twist_01_r");
            _rightLowerArmBone = FindChildRecursive(canonicalArmature, "lowerarm_r");
            _rightLowerArmTwistBone = FindChildRecursive(canonicalArmature, "lowerarm_twist_01_r");
            _rightHandBone = FindChildRecursive(canonicalArmature, "hand_r");
        }

        if (_rightHandBone == null && animator.avatar != null && animator.avatar.isHuman)
            _rightHandBone = animator.GetBoneTransform(HumanBodyBones.RightHand);
        if (_rightHandBone == null)
            _rightHandBone = FindChildRecursive(transform, "mixamorig:RightHand")
                ?? FindChildRecursive(transform, "CC_Base_R_Hand");

        if (_leftHandBone == null && animator.avatar != null && animator.avatar.isHuman)
            _leftHandBone = animator.GetBoneTransform(HumanBodyBones.LeftHand);
        if (_leftHandBone == null)
            _leftHandBone = FindChildRecursive(transform, "mixamorig:LeftHand")
                ?? FindChildRecursive(transform, "CC_Base_L_Hand");

        _rigBonesResolved = true;
    }

    private void ResolveSpineReferenceFrame(out Vector3 forward, out Vector3 up, out Vector3 right)
    {
        Transform spineRef = _spine03Bone != null ? _spine03Bone : _neckBone;
        if (spineRef != null && _hasSpineReferenceFrame)
        {
            Vector3 fwd = spineRef.rotation * _spineLocalForward;
            Vector3 upDir = spineRef.rotation * _spineLocalUp;
            if (fwd.sqrMagnitude > 1e-6f && upDir.sqrMagnitude > 1e-6f)
            {
                fwd.Normalize();
                Vector3 rightDir = Vector3.Cross(upDir, fwd);
                if (rightDir.sqrMagnitude > 1e-6f)
                {
                    rightDir.Normalize();
                    forward = fwd;
                    right = rightDir;
                    up = Vector3.Cross(fwd, rightDir).normalized;
                    return;
                }
            }
        }

        Transform frame = animator != null ? animator.transform : transform;
        forward = frame != null ? frame.forward : Vector3.forward;
        up = frame != null ? frame.up : Vector3.up;
        right = frame != null ? frame.right : Vector3.right;
    }

    // Subtle spine-relative partial additive look for the Avatar-less canonical rig.
    // Preserves 60% of clip-authored head bob and 100% of authored head roll/cant, and decays
    // smoothed spine-space angles toward zero when disallowed so attacks never inherit a stale
    // local-frame twist.
    private void ApplyGenericHeadAim()
    {
        ResolveRigBones();
        if (animator == null || _headBone == null)
            return;

        ResolveAiAndAgent();

        BundyHandIkCategory category = ResolveCurrentIkCategory();
        bool enabled = BundyPlugin.ModConfig?.ChainsawHeadAimEnabled?.Value ?? true;
        bool allowed = enabled && category == BundyHandIkCategory.Locomotion;
        bool hasTarget = false;
        Vector3 point = Vector3.zero;

        if (allowed)
        {
            if (_ai != null && _ai.TryGetChaseLookAtPoint(out point))
            {
                hasTarget = true;
            }
            else
            {
                Vector3 horizontalVelocity = _agent != null && _agent.enabled
                    ? _agent.velocity
                    : Vector3.zero;
                horizontalVelocity.y = 0f;
                if (horizontalVelocity.sqrMagnitude >=
                    HeadAimMovementSpeedThreshold * HeadAimMovementSpeedThreshold)
                {
                    point = _headBone.position + horizontalVelocity.normalized;
                    hasTarget = true;
                }
            }
        }

        ResolveSpineReferenceFrame(out Vector3 spineFwd, out Vector3 spineUp, out Vector3 spineRight);
        BundyIkVec3 ikSpineFwd = ToIkVec3(spineFwd);
        BundyIkVec3 ikSpineUp = ToIkVec3(spineUp);
        BundyIkVec3 ikSpineRight = ToIkVec3(spineRight);

        Vector3 headLookAxis = _hasHeadLookAxis ? _headLocalLookAxis : HeadLocalLookAxis;
        Vector3 authoredLook = _headBone.rotation * headLookAxis;
        BundyIkVec3 ikAuthoredLook = ToIkVec3(authoredLook);

        float targetOffsetYaw = 0f;
        float targetOffsetPitch = 0f;
        if (allowed && hasTarget)
        {
            Vector3 toTarget = point - _headBone.position;
            if (toTarget.sqrMagnitude > 0.000001f)
            {
                float yawClamp = BundyPlugin.ModConfig?.ChainsawHeadAimYawClampDegrees?.Value
                    ?? BundyHeadAimMath.DefaultYawClampDegrees;
                float pitchClamp = BundyPlugin.ModConfig?.ChainsawHeadAimPitchClampDegrees?.Value
                    ?? BundyHeadAimMath.DefaultPitchClampDegrees;

                BundyHeadAimMath.ComputeSpineRelativeTargetOffset(
                    ToIkVec3(toTarget),
                    ikAuthoredLook,
                    ikSpineFwd,
                    ikSpineUp,
                    ikSpineRight,
                    yawClamp,
                    pitchClamp,
                    BundyHeadAimMath.DefaultPartialBlendWeight,
                    out targetOffsetYaw,
                    out targetOffsetPitch);
            }
        }

        float smoothingSeconds = BundyPlugin.ModConfig?.ChainsawHeadAimSmoothingSeconds?.Value
            ?? BundyHeadAimMath.DefaultSmoothingSeconds;
        BundyHeadAimMath.StepSmoothedAngles(
            ref _headAimState,
            allowed,
            hasTarget,
            targetOffsetYaw,
            targetOffsetPitch,
            Mathf.Max(0f, Time.deltaTime),
            smoothingSeconds);

        if (Mathf.Abs(_headAimState.SmoothedYawDegrees) < 0.0001f &&
            Mathf.Abs(_headAimState.SmoothedPitchDegrees) < 0.0001f)
        {
            return;
        }

        float authoredYawDegrees = BundyHeadAimMath.ComputeAuthoredYawDegrees(
            ikAuthoredLook,
            ikSpineFwd,
            ikSpineUp,
            ikSpineRight);
        Quaternion worldCorrection = ToUnityQuat(
            BundyHeadAimMath.BuildSpineSpaceWorldOffset(
                _headAimState.SmoothedYawDegrees,
                _headAimState.SmoothedPitchDegrees,
                authoredYawDegrees,
                ikSpineFwd,
                ikSpineUp,
                ikSpineRight));

        if (_neckBone != null)
        {
            _neckBone.rotation =
                Quaternion.Slerp(Quaternion.identity, worldCorrection, BundyHeadAimMath.NeckShareWeight) *
                _neckBone.rotation;
            _headBone.rotation =
                Quaternion.Slerp(Quaternion.identity, worldCorrection, BundyHeadAimMath.HeadShareWeight) *
                _headBone.rotation;
        }
        else
        {
            _headBone.rotation = worldCorrection * _headBone.rotation;
        }
    }

    private void LateUpdate()
    {
        if (DiagnosticDisableAllIK)
        {
            if (!_loggedDisabled)
            {
                _loggedDisabled = true;
                LogIkWarning("[BundyIK] EARLY_EXIT: DiagnosticDisableAllIK=true (generic LateUpdate path)");
            }
            return;
        }

        if (animator == null)
            animator = GetComponent<Animator>();
        if (animator == null)
        {
            WarnMissingSetupOnce();
            return;
        }

        ResolveRigBones();
        if (!_restPoseCaptured)
            CaptureRestPoseFromRig();

        ApplyGenericHeadAim();
        ApplyElbowsOutOffset();

        if (genericTwoBoneGrip)
        {
            if (rightHandTarget == null)
                rightHandTarget = FindChildRecursive(transform, "BundyChainsaw_RightHandIKTarget");
            ResolveChainsawProp();
            RestoreCanonicalTargetAnchor();

            if (rightHandTarget == null)
                WarnMissingSetupOnce();
            else
                ApplyGenericTwoBoneGrip();
        }

        // Runs last after Animator, head aim, shoulder offset, and any optional hand IK so
        // upper-arm and forearm twist bones distribute axial roll cleanly every frame.
        ApplyArmTwistDrivers();
    }

    private void ApplyArmTwistDrivers()
    {
        if (_hasLeftUpperTwistRest && _leftUpperArmBone != null && _leftUpperArmTwistBone != null)
        {
            _leftUpperArmTwistBone.localRotation = ToUnityQuat(
                BundyArmTwistMath.ComputeUpperArmCounterTwistLocal(
                    ToIkQuat(_leftUpperArmRestLocalRot),
                    ToIkQuat(_leftUpperArmBone.localRotation),
                    ToIkQuat(_leftUpperArmTwistRestLocalRot),
                    ToIkVec3(_leftUpperArmLocalAxis)));
        }

        if (_hasRightUpperTwistRest && _rightUpperArmBone != null && _rightUpperArmTwistBone != null)
        {
            _rightUpperArmTwistBone.localRotation = ToUnityQuat(
                BundyArmTwistMath.ComputeUpperArmCounterTwistLocal(
                    ToIkQuat(_rightUpperArmRestLocalRot),
                    ToIkQuat(_rightUpperArmBone.localRotation),
                    ToIkQuat(_rightUpperArmTwistRestLocalRot),
                    ToIkVec3(_rightUpperArmLocalAxis)));
        }

        if (_hasLeftForearmTwistRest && _leftHandBone != null && _leftLowerArmTwistBone != null)
        {
            _leftLowerArmTwistBone.localRotation = ToUnityQuat(
                BundyArmTwistMath.ComputeForearmWristTwistLocal(
                    ToIkQuat(_leftHandRestLocalRot),
                    ToIkQuat(_leftHandBone.localRotation),
                    ToIkQuat(_leftLowerArmTwistRestLocalRot),
                    ToIkVec3(_leftForearmLocalAxis)));
        }

        if (_hasRightForearmTwistRest && _rightHandBone != null && _rightLowerArmTwistBone != null)
        {
            _rightLowerArmTwistBone.localRotation = ToUnityQuat(
                BundyArmTwistMath.ComputeForearmWristTwistLocal(
                    ToIkQuat(_rightHandRestLocalRot),
                    ToIkQuat(_rightHandBone.localRotation),
                    ToIkQuat(_rightLowerArmTwistRestLocalRot),
                    ToIkVec3(_rightForearmLocalAxis)));
        }
    }

    private void ResolveChainsawProp()
    {
        if (chainsawProp != null)
            return;

        chainsawProp = FindAncestorNamed(rightHandTarget, "BundyProp_Chainsaw");
        if (chainsawProp == null)
            chainsawProp = FindChildRecursive(transform, "BundyProp_Chainsaw");
    }

    private void RestoreCanonicalTargetAnchor()
    {
        if (!overrideAnimatedRightHandTarget || rightHandTarget == null)
            return;

        rightHandTarget.localPosition = rightHandTargetLocalAnchor;
    }

    // Optional locomotion-only upper-arm flare controlled from the debug API (defaults to 0 deg).
    private void ApplyElbowsOutOffset()
    {
        float degrees = BundyPlugin.ModConfig?.ChainsawArmElbowsOutDegrees?.Value ?? 0f;
        if (Mathf.Abs(degrees) < 0.01f || animator == null)
            return;

        BundyHandIkCategory category = ResolveCurrentIkCategory();
        if (category != BundyHandIkCategory.Locomotion)
            return;

        if (_rightUpperArmBone == null && _leftUpperArmBone == null)
            return;

        Vector3 axis = animator.transform.forward;
        if (_rightUpperArmBone != null)
            _rightUpperArmBone.rotation = Quaternion.AngleAxis(degrees, axis) * _rightUpperArmBone.rotation;
        if (_leftUpperArmBone != null)
            _leftUpperArmBone.rotation = Quaternion.AngleAxis(-degrees, axis) * _leftUpperArmBone.rotation;
    }

    private void ApplyGenericTwoBoneGrip()
    {
        if (_rightUpperArmBone == null || _rightLowerArmBone == null ||
            _rightHandBone == null || rightHandTarget == null)
        {
            WarnMissingSetupOnce();
            return;
        }

        BundyHandIkCategory category = ResolveCurrentIkCategory();
        UpdateBasicAttackBlend(category);
        float positionWeight = BundyHandIkPolicy.ResolvePositionWeight(
            category,
            stateGatedIK,
            disableBasicAttackIK,
            rightHandPositionWeight,
            basicAttackPositionWeight,
            basicAttackPeakPositionWeight,
            _basicAttackIkBlend);

        if (positionWeight <= 0.001f)
            return;

        Vector3 shoulder = _rightUpperArmBone.position;
        Vector3 elbow = _rightLowerArmBone.position;
        Vector3 hand = _rightHandBone.position;
        Vector3 requested = Vector3.Lerp(hand, rightHandTarget.position, positionWeight);
        float upperLength = Vector3.Distance(shoulder, elbow);
        float lowerLength = Vector3.Distance(elbow, hand);
        if (upperLength < 0.001f || lowerLength < 0.001f)
            return;

        // Evaluate the anatomical elbow pole in spine_03 space when bound so optional two-bone
        // IK aligns with upper-body posture rather than fighting root facing.
        ResolveSpineReferenceFrame(out Vector3 frameFwd, out Vector3 frameUp, out Vector3 frameRight);
        BundyTwoBoneIkResult solved = BundyHandIkMath.SolveTwoBoneArm(
            ToIkVec3(shoulder),
            ToIkVec3(elbow),
            ToIkVec3(hand),
            ToIkVec3(requested),
            upperLength,
            lowerLength,
            ToIkVec3(frameFwd),
            ToIkVec3(frameUp),
            ToIkVec3(frameRight),
            isRightArm: true);
        if (!solved.Solved)
            return;

        // Preserve the authored world-space wrist orientation so forearm rotation never twists
        // hand_r off the saw handle; the forearm twist driver distributes any residual roll.
        Quaternion authoredHandRotation = _rightHandBone.rotation;
        _rightUpperArmBone.rotation = ToUnityQuat(solved.UpperDeltaRotation) * _rightUpperArmBone.rotation;
        _rightLowerArmBone.rotation = ToUnityQuat(solved.LowerDeltaRotation) * _rightLowerArmBone.rotation;

        float rotationWeight = category == BundyHandIkCategory.BasicAttack
            ? Mathf.Clamp01(basicAttackRotationWeight)
            : Mathf.Clamp01(rightHandRotationWeight);
        _rightHandBone.rotation = rotationWeight > 0.001f
            ? Quaternion.Slerp(authoredHandRotation, rightHandTarget.rotation, rotationWeight)
            : authoredHandRotation;
    }

    private static BundyIkVec3 ToIkVec3(Vector3 v) => new BundyIkVec3(v.x, v.y, v.z);

    private static BundyIkQuat ToIkQuat(Quaternion q) => new BundyIkQuat(q.x, q.y, q.z, q.w);

    private static Quaternion ToUnityQuat(BundyIkQuat q) => new Quaternion(q.X, q.Y, q.Z, q.W);

    private void UpdateBasicAttackBlend(BundyHandIkCategory category)
    {
        float blendSeconds = Mathf.Max(0.01f, basicAttackBlendSeconds);
        float target = category == BundyHandIkCategory.BasicAttack && !disableBasicAttackIK ? 1f : 0f;
        _basicAttackIkBlend = Mathf.MoveTowards(_basicAttackIkBlend, target, Time.deltaTime / blendSeconds);
    }

    private void WarnMissingSetupOnce()
    {
        if (_warnedMissingSetup)
            return;

        _warnedMissingSetup = true;
        LogIkWarning(
            "[Bundy] Chainsaw right-hand IK is disabled because its Animator, target, or required arm chain is missing.");
    }

    private static Transform FindChildRecursive(Transform parent, string childName)
    {
        if (parent == null)
            return null;

        for (int i = 0; i < parent.childCount; i++)
        {
            Transform child = parent.GetChild(i);
            if (child.name == childName)
                return child;

            Transform nested = FindChildRecursive(child, childName);
            if (nested != null)
                return nested;
        }

        return null;
    }

    private static Transform FindAncestorNamed(Transform child, string targetName)
    {
        Transform current = child;
        while (current != null)
        {
            if (current.name == targetName)
                return current;
            current = current.parent;
        }

        return null;
    }

    private BundyHandIkCategory ResolveCurrentIkCategory()
    {
        if (_ikCategoryFrame == Time.frameCount)
            return _ikCategoryCached;

        _ikCategoryFrame = Time.frameCount;
        _ikCategoryCached = ResolveCurrentIkCategoryUncached();
        return _ikCategoryCached;
    }

    private BundyHandIkCategory ResolveCurrentIkCategoryUncached()
    {
        if (animator == null || animator.layerCount <= 0)
            return BundyHandIkCategory.Blocked;

        if (!stateGatedIK)
            return BundyHandIkCategory.Locomotion;

        if (animator.IsInTransition(0))
        {
            BundyHandIkCategory nextCategory = ClassifyClipInfos(animator.GetNextAnimatorClipInfo(0));
            if (nextCategory != BundyHandIkCategory.None)
                return nextCategory;
        }

        return ClassifyClipInfos(animator.GetCurrentAnimatorClipInfo(0));
    }

    private static BundyHandIkCategory ClassifyClipInfos(AnimatorClipInfo[] clips)
    {
        if (clips == null || clips.Length == 0)
            return BundyHandIkCategory.None;

        bool sawClip = false;
        bool sawLocomotion = false;

        for (int i = 0; i < clips.Length; i++)
        {
            AnimationClip clip = clips[i].clip;
            if (clip == null)
                continue;

            sawClip = true;

            BundyHandIkCategory category = BundyHandIkPolicy.ClassifyClipName(clip.name);
            if (category == BundyHandIkCategory.BasicAttack)
                return BundyHandIkCategory.BasicAttack;

            if (category == BundyHandIkCategory.Locomotion)
                sawLocomotion = true;
        }

        if (sawLocomotion)
            return BundyHandIkCategory.Locomotion;

        return sawClip ? BundyHandIkCategory.Blocked : BundyHandIkCategory.None;
    }

    private static void LogIkWarning(string message)
    {
        if (BundyPlugin.Log != null)
            BundyPlugin.Log.LogWarning(message);
        else
            Debug.LogWarning(message);
    }
}
