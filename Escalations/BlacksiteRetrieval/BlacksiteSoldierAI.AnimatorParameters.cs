using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Escalations.BlacksiteRetrieval
{
    public sealed partial class BlacksiteSoldierAI
    {
        private void TryTrigger(int parameterHash)
        {
            if (HeldStill) return; // Hit, Fire, Reload, Radio and Signal all end here while a Masked holds him.
            if (!HasParameter(parameterHash, AnimatorControllerParameterType.Trigger))
                return;
            // A trigger left latched from a culled or interrupted transition would fire
            // the moment the state becomes reachable again.
            _animator.ResetTrigger(parameterHash);
            _animator.SetTrigger(parameterHash);
        }

        // A gesture accepted a frame before the hands were taken stays latched inside the
        // animator and fires the moment the gesture state becomes reachable again, which is the
        // frame the rifle comes back. Clearing it where the hands are lost is the only way a
        // suppressed gesture stays suppressed.
        private void TryResetTrigger(int parameterHash)
        {
            if (HasParameter(parameterHash, AnimatorControllerParameterType.Trigger))
                _animator.ResetTrigger(parameterHash);
        }

        // Both authored gestures are two-handed rifle poses on layer 0, so both need the
        // hands. Cargo, the carry handback, traversal and every incapacitated state forbid them on
        // either peer; only Signal additionally yields to an engaged weapon. And both
        // are full-body base-layer states, so a moving member is refused them rather than having
        // its legs replaced (BlacksiteStancePolicy.AllowsGesture).
        private bool IsGestureParameter(string parameter)
            => parameter == SignalParameter || parameter == RadioParameter;
        private bool AllowsGesture(string parameter) => !IsGestureParameter(parameter)
            || BlacksiteStancePolicy.AllowsGesture(parameter == SignalParameter, UsesBaton, CurrentHandOwner,
                (_poseFlags.Value & AimingPoseFlag) != 0 || (_combatController?.HasCombatIntent ?? false),
                _normalizedMoveSpeed);
        private void TriggerAnimationNetworked(string parameter)
        {
            if (string.IsNullOrWhiteSpace(parameter) || !AllowsGesture(parameter))
                return;
            TryTrigger(Animator.StringToHash(parameter));
            if (NetworkObject != null && NetworkObject.IsSpawned && IsServerAuthority())
                TriggerAnimationClientRpc(parameter);
        }

        [ClientRpc]
        private void TriggerAnimationClientRpc(string parameter)
        {
            if (IsServerAuthority() || string.IsNullOrWhiteSpace(parameter) || !AllowsGesture(parameter))
                return;
            TryTrigger(Animator.StringToHash(parameter));
        }

        private void TrySetFloat(int parameterHash, float value)
        {
            if (HasParameter(parameterHash, AnimatorControllerParameterType.Float))
                _animator.SetFloat(parameterHash, value);
        }

        private void TrySetFloatDamped(
            int parameterHash,
            float value,
            float dampTime,
            float deltaTime)
        {
            if (HasParameter(parameterHash, AnimatorControllerParameterType.Float))
            {
                _animator.SetFloat(
                    parameterHash,
                    value,
                    Mathf.Max(0f, dampTime),
                    Mathf.Max(0.001f, deltaTime));
            }
        }

        // A damped float over the time since the last presented frame, or straight to the value
        // on the frame a soldier leaves Far and the budget snaps the animator to the authoritative pose.
        private void TrySetPresentedFloat(int parameterHash, float value, float presentedDelta, bool snap)
        {
            if (snap)
                TrySetFloat(parameterHash, value);
            else
                TrySetFloatDamped(parameterHash, value, AnimationFloatDampTime, presentedDelta);
        }

        private void TrySetBool(int parameterHash, bool value)
        {
            if (HasParameter(parameterHash, AnimatorControllerParameterType.Bool))
                _animator.SetBool(parameterHash, value);
        }

        private void TrySetInteger(int parameterHash, int value)
        {
            if (HasParameter(parameterHash, AnimatorControllerParameterType.Int))
                _animator.SetInteger(parameterHash, value);
        }

        private bool HasParameter(int parameterHash, AnimatorControllerParameterType type)
        {
            if (_animator == null)
                return false;

            RefreshAnimatorParameterCache();
            return _animatorParameters.TryGetValue(parameterHash, out AnimatorControllerParameterType cached)
                && cached == type;
        }

        private void RefreshAnimatorParameterCache()
        {
            // Animator.parameters allocates a fresh array per read, so the layout is
            // cached until the controller behind it is swapped or re-bound.
            RuntimeAnimatorController controller = _animator.runtimeAnimatorController;
            if (ReferenceEquals(controller, _cachedParameterController) && _parameterCacheValid)
                return;

            _cachedParameterController = controller;
            _parameterCacheValid = true;
            _animatorParameters.Clear();
            if (controller == null)
                return;

            AnimatorControllerParameter[] parameters = _animator.parameters;
            for (int i = 0; i < parameters.Length; i++)
            {
                AnimatorControllerParameter parameter = parameters[i];
                if (parameter != null)
                    _animatorParameters[parameter.nameHash] = parameter.type;
            }
        }

        private void InvalidateAnimatorParameterCache()
        {
            _cachedParameterController = null;
            _parameterCacheValid = false;
            _animatorParameters.Clear();
            _animatorStates.Clear();
        }

        // Capability by state. BlacksiteEquipmentBuild.cs declares the Climbing
        // Bool parameter on the baton controller and authors no state or transition
        // that consumes it, so a HasParameter probe would be a false positive on every baton
        // member; the shipped rifle controller has neither the parameter nor the states. Asking the
        // animator whether it can actually play the clip is the only test that cannot lie.
        internal bool HasAnimatorState(int stateHash)
        {
            if (_animator == null || _animator.runtimeAnimatorController == null)
                return false;

            RefreshAnimatorParameterCache();
            if (_animatorStates.TryGetValue(stateHash, out bool cached))
                return cached;

            bool present;
            try
            {
                present = _animator.HasState(0, stateHash);
            }
            catch
            {
                // An animator that has not bound yet answers nothing; the substitute is correct
                // until it has, and the cache is dropped with the controller.
                return false;
            }

            _animatorStates[stateHash] = present;
            return present;
        }
    }
}
